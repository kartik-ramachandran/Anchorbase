using System.Collections.Specialized;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.ServiceModel.Security;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Anchorbase.Api.A2a;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Schemas;
using EntityDescriptor = ITfoxtec.Identity.Saml2.Schemas.Metadata.EntityDescriptor;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Anchorbase.Api.Accounts;

/// <summary>
/// Single sign-on over SAML 2.0, for organisations whose identity provider speaks SAML (Okta, Entra ID, Google
/// Workspace, OneLogin, AD FS). Only sign-ins this server starts are accepted: the browser goes to the provider with an
/// AuthnRequest (HTTP-Redirect) and comes back with a Response posted to the organisation's ACS URL (HTTP-POST).
/// Sign-ins started at the provider (IdP-initiated) are refused, because nothing ties them to a browser that asked.
/// <para>
/// The ITfoxtec library checks the XML signature against the organisation's configured certificates only, on the
/// Response or on the one Assertion directly inside it, and checks audience and lifetime. This class adds what the
/// library leaves to its caller: no DTDs, strong digests only, issuer, destination and recipient, the request id
/// (stored, one use, ten minutes), the assertion id (stored, one use), and the email domain.
/// </para>
/// </summary>
public sealed class SamlService(
    AccountService accounts, ControlDb db, IHttpClientFactory httpFactory, IDataProtectionProvider protection, IOptions<AnchorOptions> options)
{
    public const string Protocol = "saml";
    public const string StateCookie = "ab_saml";

    /// <summary>How far apart this server's clock and the provider's may be.</summary>
    public static readonly TimeSpan Skew = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan RequestLife = TimeSpan.FromMinutes(10);
    private const int MaxResponseChars = 512 * 1024;
    private const int MaxMetadataBytes = 1024 * 1024;

    private const string AssertionNs = "urn:oasis:names:tc:SAML:2.0:assertion";
    private const string ProtocolNs = "urn:oasis:names:tc:SAML:2.0:protocol";
    private const string MetadataNs = "urn:oasis:names:tc:SAML:2.0:metadata";
    private const string Bearer = "urn:oasis:names:tc:SAML:2.0:cm:bearer";
    private const string Success = "urn:oasis:names:tc:SAML:2.0:status:Success";

    private static readonly string[] SignatureAlgorithms =
        [SecurityAlgorithms.RsaSha256Signature, SecurityAlgorithms.RsaSha384Signature, SecurityAlgorithms.RsaSha512Signature];

    private static readonly string[] DigestAlgorithms =
        [SecurityAlgorithms.Sha256Digest, SecurityAlgorithms.Sha384Digest, SecurityAlgorithms.Sha512Digest];

    // Attribute names the common providers use, most specific first.
    private static readonly string[] EmailAttributes =
    [
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress", "email", "Email", "emailAddress", "mail",
        "urn:oid:0.9.2342.19200300.100.1.3", "User.email",
    ];

    private static readonly string[] UpnAttributes = ["http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn", "upn"];

    private static readonly string[] NameAttributes =
        ["http://schemas.microsoft.com/identity/claims/displayname", "displayName", "name", "urn:oid:2.16.840.1.113730.3.1.241"];

    private static readonly string[] GivenNameAttributes =
        ["http://schemas.xmlsoap.org/ws/2005/05/identity/claims/givenname", "firstName", "givenName", "urn:oid:2.5.4.42"];

    private static readonly string[] SurnameAttributes =
        ["http://schemas.xmlsoap.org/ws/2005/05/identity/claims/surname", "lastName", "sn", "surname", "urn:oid:2.5.4.4"];

    private IDataProtector Protector => protection.CreateProtector("Anchorbase.Saml.v1");

    /// <summary>What an identity provider's metadata says: who it is, where people sign in, and the keys it signs with.</summary>
    public sealed record IdpSettings(string EntityId, string SsoUrl, IReadOnlyList<X509Certificate2> Certificates);

    private sealed record Pending(string OrgId, string RequestId, string Next, DateTime Expires);

    // ---------------------------------------------------------------- This server, as the provider sees it

    /// <summary>This server's entity id for one organisation. Each organisation has its own, so an assertion for one never fits another.</summary>
    public string EntityId(HttpContext http, string orgId) => $"{A2aServer.BaseUrl(http, options.Value)}/auth/saml/{orgId}";

    /// <summary>Where the provider posts its response (the assertion consumer service).</summary>
    public string AcsUrl(HttpContext http, string orgId) => $"{EntityId(http, orgId)}/acs";

    public string MetadataUrl(HttpContext http, string orgId) => $"{EntityId(http, orgId)}/metadata";

    /// <summary>The ACS takes a form posted by the provider's page, so it cannot carry the studio header.</summary>
    public static bool IsAcs(PathString path) =>
        path.StartsWithSegments("/auth/saml", out var rest) && rest.Value is { } r
        && r.EndsWith("/acs", StringComparison.Ordinal) && r.Count(c => c == '/') == 2;

    /// <summary>The service provider metadata to give the identity provider: entity id and ACS URL.</summary>
    public string SpMetadata(HttpContext http, string orgId)
    {
        XNamespace md = MetadataNs;
        var root = new XElement(md + "EntityDescriptor", new XAttribute("entityID", EntityId(http, orgId)),
            new XElement(md + "SPSSODescriptor",
                new XAttribute("AuthnRequestsSigned", "false"),
                new XAttribute("WantAssertionsSigned", "true"),
                new XAttribute("protocolSupportEnumeration", ProtocolNs),
                new XElement(md + "NameIDFormat", "urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress"),
                new XElement(md + "AssertionConsumerService",
                    new XAttribute("Binding", ProtocolBindings.HttpPost.OriginalString),
                    new XAttribute("Location", AcsUrl(http, orgId)),
                    new XAttribute("index", "0"),
                    new XAttribute("isDefault", "true"))));
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + root;
    }

    // ---------------------------------------------------------------- The identity provider's metadata

    /// <summary>Reads the provider's metadata from pasted XML, or else from its URL.</summary>
    public async Task<IdpSettings> ReadMetadataAsync(string? xml, string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            if (string.IsNullOrWhiteSpace(url))
                throw new ApiError(422, "invalid", "Paste your identity provider's SAML metadata, or give its metadata URL.");
            xml = await FetchMetadataAsync(url.Trim(), ct);
        }

        return ParseMetadata(xml, options.Value.AllowPrivateNetworkTargets);
    }

    private async Task<string> FetchMetadataAsync(string url, CancellationToken ct)
    {
        var uri = await NetworkGuard.CheckAsync(url, options.Value, ct);
        try
        {
            using var res = await httpFactory.CreateClient(SsoService.HttpClientName).GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) throw new ApiError(422, "invalid", $"Could not read the metadata from {uri} ({(int)res.StatusCode}).");
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int n;
            while ((n = await stream.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, n);
                if (buffer.Length > MaxMetadataBytes) throw new ApiError(422, "invalid", "That metadata is larger than 1 MB.");
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new ApiError(422, "invalid", $"Could not read the metadata from {uri}: {e.Message}");
        }
    }

    /// <summary>The entity id, the HTTP-Redirect sign-in URL and the signing certificates (RSA, 2048 bits or more).</summary>
    internal static IdpSettings ParseMetadata(string xml, bool allowHttp = false)
    {
        try { SafeXml(xml); }
        catch (XmlException e) { throw new ApiError(422, "invalid", $"That metadata is not valid XML, or has a DTD (not allowed): {e.Message}"); }

        EntityDescriptor entity;
        try { entity = new EntityDescriptor().ReadIdPSsoDescriptor(xml); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new ApiError(422, "invalid", $"That is not SAML identity provider metadata: {e.Message}");
        }

        var idp = entity.IdPSsoDescriptor
            ?? throw new ApiError(422, "invalid", "That metadata describes no identity provider (it has no IDPSSODescriptor).");
        if (string.IsNullOrWhiteSpace(entity.EntityId)) throw new ApiError(422, "invalid", "That metadata has no entityID.");

        var sso = idp.SingleSignOnServices?
            .FirstOrDefault(s => s.Binding?.OriginalString == ProtocolBindings.HttpRedirect.OriginalString)?.Location
            ?? throw new ApiError(422, "invalid", "The identity provider's metadata has no sign-in URL for the HTTP-Redirect binding.");
        if (!sso.IsAbsoluteUri || (sso.Scheme != Uri.UriSchemeHttps && !(allowHttp && sso.Scheme == Uri.UriSchemeHttp)))
            throw new ApiError(422, "invalid", "The identity provider's sign-in URL must use https.");

        List<X509Certificate2> certs;
        try { certs = idp.SigningCertificates?.ToList() ?? []; } // Read lazily by the library: a bad one fails here.
        catch (CryptographicException e) { throw new ApiError(422, "invalid", $"A signing certificate in that metadata cannot be read: {e.Message}"); }
        if (certs.Count == 0) throw new ApiError(422, "invalid", "The metadata has no signing certificate.");
        foreach (var c in certs)
        {
            using var rsa = c.GetRSAPublicKey();
            if (rsa is null || rsa.KeySize < 2048)
                throw new ApiError(422, "invalid", $"The signing certificate {c.Subject} must have an RSA key of 2048 bits or more.");
        }

        return new IdpSettings(entity.EntityId.Trim(), sso.OriginalString, certs);
    }

    public static IReadOnlyList<X509Certificate2> Certificates(Organization org) =>
        (org.SamlCertificates ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(c => X509CertificateLoader.LoadCertificate(Convert.FromBase64String(c))).ToList();

    public static string StoreCertificates(IdpSettings idp) => string.Join(',', idp.Certificates.Select(c => Convert.ToBase64String(c.RawData)));

    /// <summary>The SHA-256 fingerprint, as providers show it.</summary>
    public static string Fingerprint(X509Certificate2 c) =>
        string.Join(':', Convert.ToHexString(SHA256.HashData(c.RawData)).Chunk(2).Select(pair => new string(pair)));

    // ---------------------------------------------------------------- Sign-in

    /// <summary>Remembers the request (here and in a cookie for this browser) and returns where to send the browser.</summary>
    public async Task<string> StartAsync(HttpContext http, Organization org, string next, CancellationToken ct)
    {
        var request = new Saml2AuthnRequest(Config(http, org))
        {
            AssertionConsumerServiceUrl = new Uri(AcsUrl(http, org.Id)),
            ProtocolBinding = ProtocolBindings.HttpPost,
        };
        var binding = new Saml2RedirectBinding().Bind(request);

        var now = Clock.Now();
        await db.SamlMessageIds.Where(m => m.ExpiresAt < now).ExecuteDeleteAsync(ct);
        db.SamlMessageIds.Add(new SamlMessageId
        {
            Id = Key("request", org.Id, request.IdAsString), Kind = "request", OrganizationId = org.Id, ExpiresAt = now.Add(RequestLife),
        });
        await db.SaveChangesAsync(ct);

        var pending = new Pending(org.Id, request.IdAsString, next, now.Add(RequestLife));
        http.Response.Cookies.Append(StateCookie, Protector.Protect(JsonSerializer.Serialize(pending)), StateCookieOptions(http));
        return binding.RedirectLocation.OriginalString;
    }

    /// <summary>
    /// The provider posts its response from its own site, and browsers leave SameSite=Lax cookies off such a post. So the
    /// cookie that ties the response to this browser is SameSite=None, which browsers accept only when it is Secure:
    /// over https, or on localhost.
    /// </summary>
    private static CookieOptions StateCookieOptions(HttpContext http)
    {
        var secure = http.Request.IsHttps || http.Request.Host.Host is "localhost" or "127.0.0.1" or "[::1]";
        return new CookieOptions
        {
            HttpOnly = true,
            Secure = secure,
            SameSite = secure ? SameSiteMode.None : SameSiteMode.Lax,
            Path = "/auth/saml",
            MaxAge = RequestLife,
        };
    }

    /// <summary>Checks the posted response from start to finish and signs the person in. Anything wrong refuses the sign-in.</summary>
    public async Task<(User User, string Next)> CompleteAsync(HttpContext http, string orgId, CancellationToken ct)
    {
        var raw = http.Request.Cookies[StateCookie];
        http.Response.Cookies.Delete(StateCookie, StateCookieOptions(http));
        if (string.IsNullOrEmpty(raw)) throw new ApiError(400, "sso_expired", "The sign-in took too long or started in another browser. Try again.");

        Pending pending;
        try { pending = JsonSerializer.Deserialize<Pending>(Protector.Unprotect(raw))!; }
        catch (Exception e) when (e is CryptographicException or JsonException) { throw new ApiError(400, "sso_expired", "The sign-in could not be checked. Try again."); }
        if (pending.Expires < Clock.Now() || pending.OrgId != orgId)
            throw new ApiError(400, "sso_state", "The sign-in could not be matched to this browser. Try again.");

        var org = await db.Organizations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orgId, ct);
        if (org is not { SsoEnabled: true, SsoProtocol: Protocol }) throw new ApiError(400, "no_sso", "Single sign-on is no longer set up for this organisation.");

        if (!http.Request.HasFormContentType) throw new ApiError(400, "sso_failed", "The identity provider sent no SAML response.");
        var form = await http.Request.ReadFormAsync(ct);
        var posted = form["SAMLResponse"];
        if (posted.Count != 1 || string.IsNullOrEmpty(posted[0]) || posted[0]!.Length > MaxResponseChars)
            throw new ApiError(400, "sso_failed", "The identity provider sent no SAML response.");
        var encoded = posted[0]!;
        string xml;
        try { xml = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
        catch (FormatException) { throw Invalid("The SAML response is not base64."); }
        Precheck(xml);

        // The library: the signature (configured certificates only, on the Response or on its one Assertion, which must
        // be the element signed), the Response's issuer, the audience and the lifetime.
        var response = new Saml2AuthnResponse(Config(http, org));
        response.Saml2SecurityTokenHandler.TokenValidationParameters.ClockSkew = Skew;
        var request = new ITfoxtec.Identity.Saml2.Http.HttpRequest
        {
            Method = "POST", Form = new NameValueCollection { ["SAMLResponse"] = encoded }, Query = new NameValueCollection(), QueryString = "",
        };
        try { new Saml2PostBinding().Unbind(request, response); }
        catch (Exception e) when (e is not OperationCanceledException) { throw Invalid($"The identity provider's response did not check out: {e.Message}"); }
        if (response.Status != Saml2StatusCodes.Success) throw new ApiError(400, "sso_failed", "Your identity provider did not sign you in.");

        // Then, read from the very element whose signature was checked: the one Assertion directly in the Response.
        var root = response.XmlDocument.DocumentElement!;
        var assertions = Children(root, "Assertion").ToList();
        if (assertions.Count != 1) throw Invalid("The response must hold exactly one assertion.");
        var assertion = assertions[0];

        var acs = AcsUrl(http, org.Id);
        var now = Clock.Now();
        if (Attr(root, "Destination") is { } destination && destination != acs) throw Invalid("The response was meant for another address (Destination).");
        if (Attr(root, "InResponseTo") is not { } answers)
            throw new ApiError(400, "sso_request", "Sign-ins started at the identity provider are not accepted. Start from the Anchorbase sign-in page.");
        if (answers != pending.RequestId)
            throw new ApiError(400, "sso_request", "The response does not answer the sign-in this browser started. Try again.");

        if (Child(assertion, "Issuer")?.InnerText.Trim() != org.SamlEntityId) throw Invalid("The assertion was issued by another identity provider.");
        var conditions = Child(assertion, "Conditions") ?? throw Invalid("The assertion has no conditions.");
        CheckWindow(conditions, now, "assertion");
        var restrictions = Children(conditions, "AudienceRestriction").ToList();
        var spEntityId = EntityId(http, org.Id);
        if (restrictions.Count == 0 || restrictions.Any(r => !Children(r, "Audience").Any(a => a.InnerText.Trim() == spEntityId)))
            throw Invalid("The assertion is meant for another service (Audience).");

        var subject = Child(assertion, "Subject") ?? throw Invalid("The assertion has no subject.");
        CheckBearer(subject, acs, pending.RequestId, now);

        // Who it is, and that the address is on a domain the organisation proved it controls (as for OpenID Connect).
        var attributes = Attributes(assertion);
        string? First(string[] names) => names.Select(n => attributes.GetValueOrDefault(n)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var nameId = Child(subject, "NameID")?.InnerText.Trim();
        var addr = AccountService.Normalize(First(EmailAttributes) ?? (nameId?.Contains('@') == true ? nameId : null) ?? First(UpnAttributes));
        if (addr.Count(c => c == '@') != 1) throw Invalid("The identity provider did not say who you are (no email address).");
        if (!OrgDto.Verified(org).Contains(AccountService.DomainOf(addr), StringComparer.OrdinalIgnoreCase))
            throw new ApiError(403, "sso_domain", $"{addr} is not on one of {org.Name}'s verified domains.");
        var name = First(NameAttributes) ?? string.Join(' ', new[] { First(GivenNameAttributes), First(SurnameAttributes) }.Where(s => !string.IsNullOrWhiteSpace(s)));

        // Each assertion once, and each request once.
        var assertionId = Attr(assertion, "ID") ?? throw Invalid("The assertion has no ID.");
        var until = Time(Attr(conditions, "NotOnOrAfter")) ?? now;
        db.SamlMessageIds.Add(new SamlMessageId
        {
            Id = Key("assertion", org.SamlEntityId!, assertionId), Kind = "assertion", OrganizationId = org.Id,
            ExpiresAt = (until > now ? until : now).Add(Skew), UsedAt = now,
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            throw new ApiError(400, "sso_replay", "This sign-in response was already used. Start again from the sign-in page.");
        }

        var requestKey = Key("request", org.Id, pending.RequestId);
        var used = await db.SamlMessageIds
            .Where(m => m.Id == requestKey && m.UsedAt == null && m.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.UsedAt, now), ct);
        if (used != 1) throw new ApiError(400, "sso_request", "That sign-in was already finished, or took too long. Try again.");

        var user = await accounts.SsoUserAsync(org, addr, name, ct);
        return (user, pending.Next);
    }

    private Saml2Configuration Config(HttpContext http, Organization org)
    {
        var config = new Saml2Configuration
        {
            Issuer = EntityId(http, org.Id),
            SingleSignOnDestination = new Uri(org.SamlSsoUrl!),
            AllowedIssuer = org.SamlEntityId,
            // The trust is the configured certificate itself, as providers' certificates are mostly self-signed: no chain.
            CertificateValidationMode = X509CertificateValidationMode.None,
            RevocationMode = X509RevocationMode.NoCheck,
            AudienceRestricted = true,
            DetectReplayedTokens = false, // Done in the control plane instead, so it holds across servers.
        };
        config.AllowedAudienceUris.Add(config.Issuer);
        config.SignatureValidationAlgorithms.AddRange(SignatureAlgorithms);
        config.XmlCanonicalizationValidationMethods.Add(SignedXml.XmlDsigExcC14NTransformUrl);
        config.SignatureValidationCertificates.AddRange(Certificates(org));
        return config;
    }

    /// <summary>Before the library sees it: XML without a DTD, a Response, a status of success and strong digests.</summary>
    private static void Precheck(string xml)
    {
        XmlDocument doc;
        try { doc = SafeXml(xml); }
        catch (XmlException e) { throw Invalid($"The SAML response is not valid XML, or has a DTD (not allowed): {e.Message}"); }

        var root = doc.DocumentElement;
        if (root is null || root.LocalName != "Response" || root.NamespaceURI != ProtocolNs) throw Invalid("That is not a SAML response.");
        var status = Child(root, "Status", ProtocolNs);
        var code = status is null ? null : Attr(Child(status, "StatusCode", ProtocolNs), "Value");
        if (code != Success)
        {
            var message = status is null ? null : Child(status, "StatusMessage", ProtocolNs)?.InnerText.Trim();
            throw new ApiError(400, "sso_failed", $"Your identity provider did not sign you in: {(string.IsNullOrEmpty(message) ? code ?? "no status" : message)}");
        }

        foreach (XmlElement digest in doc.GetElementsByTagName("DigestMethod", SignedXml.XmlDsigNamespaceUrl))
        {
            if (!DigestAlgorithms.Contains(digest.GetAttribute("Algorithm")))
                throw Invalid("The response is signed with a weak digest. Use SHA-256 in your identity provider.");
        }
    }

    /// <summary>Parses XML with DTDs refused: no entity expansion and no external entities (XXE).</summary>
    internal static XmlDocument SafeXml(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var doc = new XmlDocument { XmlResolver = null, PreserveWhitespace = true };
        doc.Load(reader);
        return doc;
    }

    /// <summary>A bearer confirmation sent to this ACS, in answer to this request, and still in date: the Web SSO profile's rule.</summary>
    private static void CheckBearer(XmlElement subject, string acs, string requestId, DateTime now)
    {
        string? problem = null;
        foreach (var confirmation in Children(subject, "SubjectConfirmation"))
        {
            if (Attr(confirmation, "Method") != Bearer) continue;
            var data = Child(confirmation, "SubjectConfirmationData");
            if (data is null) problem ??= "The assertion's subject confirmation has no data.";
            else if (Attr(data, "Recipient") != acs) problem ??= "The assertion was meant for another address (Recipient).";
            else if (Attr(data, "InResponseTo") != requestId) problem = "The assertion does not answer the sign-in this browser started.";
            else if (Time(Attr(data, "NotOnOrAfter")) is not { } until || now >= until.Add(Skew)) problem = "The assertion has expired.";
            else if (Time(Attr(data, "NotBefore")) is { } from && now < from.Subtract(Skew)) problem = "The assertion is not valid yet.";
            else return;
        }

        throw Invalid(problem ?? "The assertion has no bearer subject confirmation.");
    }

    /// <summary>NotBefore and NotOnOrAfter, with a little allowance for clock differences. NotOnOrAfter is required.</summary>
    private static void CheckWindow(XmlElement conditions, DateTime now, string what)
    {
        if (Time(Attr(conditions, "NotOnOrAfter")) is not { } until) throw Invalid($"The {what} has no expiry (NotOnOrAfter).");
        if (now >= until.Add(Skew)) throw Invalid($"The {what} has expired.");
        if (Time(Attr(conditions, "NotBefore")) is { } from && now < from.Subtract(Skew)) throw Invalid($"The {what} is not valid yet.");
    }

    /// <summary>Attribute name to its first value. InnerText joins every text node, so a comment cannot cut a value short.</summary>
    private static Dictionary<string, string> Attributes(XmlElement assertion)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var statement in Children(assertion, "AttributeStatement"))
        {
            foreach (var attribute in Children(statement, "Attribute"))
            {
                if (Attr(attribute, "Name") is { } name && Children(attribute, "AttributeValue").FirstOrDefault() is { } value)
                    result.TryAdd(name, value.InnerText.Trim());
            }
        }

        return result;
    }

    private static string Key(string kind, string scope, string id) => Keys.Hash($"{kind}|{scope}|{id}");

    private static ApiError Invalid(string message) => new(400, "sso_invalid", message);

    private static IEnumerable<XmlElement> Children(XmlElement parent, string name, string ns = AssertionNs) =>
        parent.ChildNodes.OfType<XmlElement>().Where(e => e.LocalName == name && e.NamespaceURI == ns);

    private static XmlElement? Child(XmlElement? parent, string name, string ns = AssertionNs) =>
        parent is null ? null : Children(parent, name, ns).FirstOrDefault();

    private static string? Attr(XmlElement? e, string name) => e?.GetAttributeNode(name)?.Value;

    private static DateTime? Time(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { return XmlConvert.ToDateTime(value, XmlDateTimeSerializationMode.Utc); }
        catch (FormatException) { throw Invalid($"The time {value} in the assertion is not valid."); }
    }
}
