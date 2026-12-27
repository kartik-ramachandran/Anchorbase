using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Web;
using System.Xml;
using Anchorbase.Api.Accounts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>
/// SAML 2.0 single sign-on against an identity provider built here: its own key and certificate, and responses it
/// signs (or forges) for each test. One organisation, Ledger Co, proves ledger.test and signs in through it.
/// </summary>
public sealed class SamlTests(SamlTests.Fixture f) : IClassFixture<SamlTests.Fixture>
{
    private const string Password = "correct horse battery";

    // ---------------------------------------------------------------- A test identity provider

    public sealed class TestIdp
    {
        public const string EntityId = "https://idp.test/saml";
        public const string SsoUrl = "https://idp.test/saml/sso";
        public const string MetadataUrl = "https://idp.test/saml/metadata";
        public readonly X509Certificate2 Cert = MakeCert("CN=Ledger Test IdP");

        public static X509Certificate2 MakeCert(string subject)
        {
            var rsa = RSA.Create(2048);
            var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        }

        public string Metadata() =>
            $"""<md:EntityDescriptor xmlns:md="urn:oasis:names:tc:SAML:2.0:metadata" entityID="{EntityId}"><md:IDPSSODescriptor WantAuthnRequestsSigned="false" protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol"><md:KeyDescriptor use="signing"><ds:KeyInfo xmlns:ds="http://www.w3.org/2000/09/xmldsig#"><ds:X509Data><ds:X509Certificate>{Convert.ToBase64String(Cert.RawData)}</ds:X509Certificate></ds:X509Data></ds:KeyInfo></md:KeyDescriptor><md:NameIDFormat>urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress</md:NameIDFormat><md:SingleSignOnService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST" Location="{SsoUrl}"/><md:SingleSignOnService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-Redirect" Location="{SsoUrl}"/></md:IDPSSODescriptor></md:EntityDescriptor>""";
    }

    /// <summary>What goes in one response. Defaults make a good one; each test changes one thing.</summary>
    public sealed record Reply
    {
        public string? InResponseTo { get; init; }
        public string? AssertionInResponseTo { get; init; }
        public string? Recipient { get; init; }
        public string? Destination { get; init; }
        public string? Audience { get; init; }
        public string Email { get; init; } = "alice@ledger.test";
        public string Issuer { get; init; } = TestIdp.EntityId;
        public DateTime NotBefore { get; init; } = DateTime.UtcNow.AddMinutes(-1);
        public DateTime NotOnOrAfter { get; init; } = DateTime.UtcNow.AddMinutes(5);
        public string Sign { get; init; } = "assertion"; // assertion, response or none
        public X509Certificate2? SignWith { get; init; }
        public string AssertionId { get; init; } = "_a" + Guid.NewGuid().ToString("N");
        public bool OmitInResponseTo { get; init; }
    }

    private static string Time(DateTime t) => XmlConvert.ToString(t, XmlDateTimeSerializationMode.Utc);

    private static XmlDocument Build(Reply r)
    {
        var irt = r.OmitInResponseTo ? "" : $" InResponseTo=\"{r.InResponseTo}\"";
        var airt = r.OmitInResponseTo ? "" : $" InResponseTo=\"{r.AssertionInResponseTo ?? r.InResponseTo}\"";
        var xml =
            $"""<samlp:Response xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion" ID="_r{Guid.NewGuid():N}" Version="2.0" IssueInstant="{Time(DateTime.UtcNow)}" Destination="{r.Destination}"{irt}><saml:Issuer>{r.Issuer}</saml:Issuer><samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></samlp:Status><saml:Assertion ID="{r.AssertionId}" Version="2.0" IssueInstant="{Time(DateTime.UtcNow)}"><saml:Issuer>{r.Issuer}</saml:Issuer><saml:Subject><saml:NameID Format="urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress">{r.Email}</saml:NameID><saml:SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer"><saml:SubjectConfirmationData{airt} NotOnOrAfter="{Time(r.NotOnOrAfter)}" Recipient="{r.Recipient}"/></saml:SubjectConfirmation></saml:Subject><saml:Conditions NotBefore="{Time(r.NotBefore)}" NotOnOrAfter="{Time(r.NotOnOrAfter)}"><saml:AudienceRestriction><saml:Audience>{r.Audience}</saml:Audience></saml:AudienceRestriction></saml:Conditions><saml:AuthnStatement AuthnInstant="{Time(DateTime.UtcNow)}" SessionIndex="_s1"><saml:AuthnContext><saml:AuthnContextClassRef>urn:oasis:names:tc:SAML:2.0:ac:classes:PasswordProtectedTransport</saml:AuthnContextClassRef></saml:AuthnContext></saml:AuthnStatement><saml:AttributeStatement><saml:Attribute Name="email"><saml:AttributeValue>{r.Email}</saml:AttributeValue></saml:Attribute><saml:Attribute Name="displayName"><saml:AttributeValue>Alice Ledger</saml:AttributeValue></saml:Attribute></saml:AttributeStatement></saml:Assertion></samlp:Response>""";
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);
        return doc;
    }

    private static XmlElement AssertionOf(XmlDocument doc) =>
        (XmlElement)doc.GetElementsByTagName("Assertion", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;

    /// <summary>An enveloped signature over the element, placed after its Issuer, as providers do.</summary>
    private static void SignElement(XmlElement element, X509Certificate2 cert)
    {
        var signed = new SignedXml(element) { SigningKey = cert.GetRSAPrivateKey() };
        signed.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        signed.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
        var reference = new Reference("#" + element.GetAttribute("ID")) { DigestMethod = SignedXml.XmlDsigSHA256Url };
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signed.AddReference(reference);
        signed.KeyInfo = new KeyInfo();
        signed.KeyInfo.AddClause(new KeyInfoX509Data(cert));
        signed.ComputeSignature();
        var issuer = element.ChildNodes.OfType<XmlElement>().First(e => e.LocalName == "Issuer");
        element.InsertAfter(element.OwnerDocument.ImportNode(signed.GetXml(), true), issuer);
    }

    private XmlDocument Signed(Reply r)
    {
        var doc = Build(r);
        var cert = r.SignWith ?? f.Idp.Cert;
        if (r.Sign == "assertion") SignElement(AssertionOf(doc), cert);
        else if (r.Sign == "response") SignElement(doc.DocumentElement!, cert);
        return doc;
    }

    // ---------------------------------------------------------------- The host, the organisation and a browser

    private sealed class FakeDns : DomainTxtLookup
    {
        public readonly Dictionary<string, string> Records = new();

        public override Task<IReadOnlyList<string>> TxtAsync(string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Records.TryGetValue(name, out var v) ? [v] : []);
    }

    /// <summary>Serves the identity provider's metadata at its URL.</summary>
    private sealed class MetadataServer(TestIdp idp) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.ToString() == TestIdp.MetadataUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(idp.Metadata(), Encoding.UTF8, "application/samlmetadata+xml") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public sealed class Fixture : IAsyncLifetime
    {
        public readonly TestIdp Idp = new();
        private readonly FakeDns _dns = new();
        public TestHost Host { get; private set; } = null!;
        public HttpClient Owner { get; private set; } = null!;
        public string OrgId { get; private set; } = "";
        public string EntityId => $"https://localhost/auth/saml/{OrgId}";
        public string Acs => $"{EntityId}/acs";

        public async Task InitializeAsync()
        {
            Host = new TestHost
            {
                ExtraServices = s =>
                {
                    s.AddHttpClient(SsoService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new MetadataServer(Idp));
                    s.AddSingleton<DomainTxtLookup>(_dns);
                },
            };
            Owner = Host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = true });
            Owner.DefaultRequestHeaders.Add("X-Anchorbase-Studio", "1");
            var signup = await Owner.PostAsJsonAsync("/auth/signup", new { email = "boss@ledger.test", password = Password, name = "Boss", organization = "Ledger Co" });
            OrgId = (await signup.Json())["organizations"]![0]!["id"]!.GetValue<string>();

            // From the metadata URL, then the domain proved with its DNS record.
            var saved = await Owner.PutAsJsonAsync($"/v1/orgs/{OrgId}/sso", new { protocol = "saml", metadataUrl = TestIdp.MetadataUrl, domains = new[] { "ledger.test" } });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var proof = (await (await Owner.GetAsync($"/v1/orgs/{OrgId}/sso")).Json())["verification"]![0]!;
            _dns.Records[proof["name"]!.GetValue<string>()] = proof["value"]!.GetValue<string>();
            var verified = await (await Owner.PostAsync($"/v1/orgs/{OrgId}/sso/verify", null)).Json();
            Assert.True(verified["domains"]![0]!["verified"]!.GetValue<bool>());
        }

        public Task DisposeAsync()
        {
            Host.Dispose();
            return Task.CompletedTask;
        }
    }

    /// <summary>A browser that keeps its cookies by hand, so a test can resend an old one. It never sends the studio header.</summary>
    private sealed class Browser(HttpClient client)
    {
        public readonly Dictionary<string, string> Cookies = new();
        public readonly List<string> SetCookies = [];

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req)
        {
            if (Cookies.Count > 0) req.Headers.Add("Cookie", string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}")));
            var res = await client.SendAsync(req);
            if (res.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var v in values)
                {
                    SetCookies.Add(v);
                    var pair = v.Split(';')[0];
                    var (name, value) = (pair[..pair.IndexOf('=')], pair[(pair.IndexOf('=') + 1)..]);
                    if (value.Length == 0 || v.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)) Cookies.Remove(name);
                    else Cookies[name] = value;
                }
            }

            return res;
        }

        public Task<HttpResponseMessage> GetAsync(string url) => SendAsync(new HttpRequestMessage(HttpMethod.Get, url));
    }

    private Browser NewBrowser() =>
        new(f.Host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false }));

    /// <summary>Starts a sign-in and returns the AuthnRequest the browser was sent to the provider with.</summary>
    private static async Task<XmlDocument> StartAsync(Browser b, string email = "alice@ledger.test", string next = "/app")
    {
        var start = await b.GetAsync($"/auth/sso/start?email={Uri.EscapeDataString(email)}&next={Uri.EscapeDataString(next)}");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var location = start.Headers.Location!;
        Assert.StartsWith(TestIdp.SsoUrl + "?", location.ToString());
        var encoded = HttpUtility.ParseQueryString(location.Query)["SAMLRequest"]!;
        using var inflate = new DeflateStream(new MemoryStream(Convert.FromBase64String(encoded)), CompressionMode.Decompress);
        var doc = new XmlDocument();
        doc.LoadXml(new StreamReader(inflate).ReadToEnd());
        return doc;
    }

    private static string RequestId(XmlDocument authn) => authn.DocumentElement!.GetAttribute("ID");

    /// <summary>A good reply to the request: right audience, recipient, destination and request id.</summary>
    private Reply GoodReply(XmlDocument authn) => new() { InResponseTo = RequestId(authn), Recipient = f.Acs, Destination = f.Acs, Audience = f.EntityId };

    private async Task<HttpResponseMessage> PostAsync(Browser b, string responseXml, string? orgId = null) =>
        await b.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/auth/saml/{orgId ?? f.OrgId}/acs")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(responseXml)) }),
        });

    private static string ErrorOf(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
        var location = res.Headers.Location!.ToString();
        Assert.StartsWith("/login?error=", location);
        return HttpUtility.UrlDecode(location["/login?error=".Length..]);
    }

    private static async Task AssertSignedOutAsync(Browser b) =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.GetAsync("/auth/me")).StatusCode);

    /// <summary>Starts a sign-in, posts the reply built from it, and checks it is refused with the given words.</summary>
    private async Task RefusedAsync(Func<Reply, Reply> change, string expected, Action<XmlDocument>? tamper = null)
    {
        var b = NewBrowser();
        var authn = await StartAsync(b);
        var doc = Signed(change(GoodReply(authn)));
        tamper?.Invoke(doc);
        var error = ErrorOf(await PostAsync(b, doc.OuterXml));
        Assert.Contains(expected, error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(b.SetCookies, c => c.StartsWith(AccountService.CookieName + "=") && !c.StartsWith(AccountService.CookieName + "=;"));
        await AssertSignedOutAsync(b);
    }

    // ---------------------------------------------------------------- Tests

    [Fact]
    public async Task Configures_from_metadata_and_signs_people_in()
    {
        // What the owner gives the identity provider, and what it read from the provider's metadata.
        var settings = await (await f.Owner.GetAsync($"/v1/orgs/{f.OrgId}/sso")).Json();
        Assert.True(settings["enabled"]!.GetValue<bool>());
        Assert.Equal("saml", settings["protocol"]!.GetValue<string>());
        var saml = settings["saml"]!;
        Assert.Equal(f.EntityId, saml["entityId"]!.GetValue<string>());
        Assert.Equal(f.Acs, saml["acsUrl"]!.GetValue<string>());
        Assert.Equal(TestIdp.EntityId, saml["idpEntityId"]!.GetValue<string>());
        Assert.Equal(TestIdp.SsoUrl, saml["idpSsoUrl"]!.GetValue<string>());
        Assert.Equal(TestIdp.MetadataUrl, saml["idpMetadataUrl"]!.GetValue<string>());
        Assert.Equal(SamlService.Fingerprint(f.Idp.Cert), saml["certificates"]![0]!["fingerprint"]!.GetValue<string>());

        // This server's metadata, at a stable public URL.
        var metadata = await NewBrowser().GetAsync($"/auth/saml/{f.OrgId}/metadata");
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        var md = await metadata.Content.ReadAsStringAsync();
        Assert.Contains($"entityID=\"{f.EntityId}\"", md);
        Assert.Contains($"Location=\"{f.Acs}\"", md);
        Assert.Equal(HttpStatusCode.NotFound, (await NewBrowser().GetAsync("/auth/saml/org_nope/metadata")).StatusCode);

        // The sign-in page learns the organisation uses SAML.
        var check = await (await NewBrowser().GetAsync("/auth/sso/check?email=alice@ledger.test")).Json();
        Assert.Equal("saml", check["protocol"]!.GetValue<string>());

        // The request: from this organisation's entity id, asking for the response at its ACS.
        var alice = NewBrowser();
        var authn = await StartAsync(alice, next: "/app#tables");
        Assert.Equal(TestIdp.SsoUrl, authn.DocumentElement!.GetAttribute("Destination"));
        Assert.Equal(f.Acs, authn.DocumentElement.GetAttribute("AssertionConsumerServiceURL"));
        Assert.Equal(f.EntityId, authn.GetElementsByTagName("Issuer", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!.InnerText);
        var state = alice.SetCookies.Single(c => c.StartsWith(SamlService.StateCookie + "="));
        Assert.Contains("samesite=none", state, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", state, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", state, StringComparison.OrdinalIgnoreCase);

        // A signed assertion signs Alice in, makes her account and puts her in the organisation.
        var back = await PostAsync(alice, Signed(GoodReply(authn)).OuterXml);
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        Assert.Equal("/app#tables", back.Headers.Location!.ToString());
        var me = await (await alice.GetAsync("/auth/me")).Json();
        Assert.Equal("alice@ledger.test", me["user"]!["email"]!.GetValue<string>());
        Assert.Equal("Alice Ledger", me["user"]!["name"]!.GetValue<string>());
        Assert.Equal("member", me["organizations"]![0]!["role"]!.GetValue<string>());

        // Signed in already, she signs in again: the provider's form post carries no studio header, and needs none.
        var again = await StartAsync(alice);
        Assert.Equal("/app", (await PostAsync(alice, Signed(GoodReply(again)).OuterXml)).Headers.Location!.ToString());

        // A signed Response (rather than a signed assertion) is fine too.
        var bob = NewBrowser();
        var authn2 = await StartAsync(bob, "bob@ledger.test");
        var ok = await PostAsync(bob, Signed(GoodReply(authn2) with { Email = "bob@ledger.test", Sign = "response" }).OuterXml);
        Assert.Equal("/app", ok.Headers.Location!.ToString());
        Assert.Equal("bob@ledger.test", (await (await bob.GetAsync("/auth/me")).Json())["user"]!["email"]!.GetValue<string>());

        // Pasting the metadata works as well as its URL; each change is in the organisation's log.
        var pasted = await f.Owner.PutAsJsonAsync($"/v1/orgs/{f.OrgId}/sso", new { protocol = "saml", metadata = f.Idp.Metadata(), domains = new[] { "ledger.test" } });
        Assert.Equal(HttpStatusCode.OK, pasted.StatusCode);
        var log = new List<(string Action, string? Target, string? Detail)>();
        f.Host.WithControl(db => log.AddRange(db.OrgAudit.Where(e => e.OrganizationId == f.OrgId && e.Action.StartsWith("sso.")).ToList()
            .Select(e => (e.Action, e.Target, e.Detail))));
        var first = log.First(e => e.Action == "sso.updated");
        Assert.Equal(TestIdp.EntityId, first.Target);
        Assert.Contains(SamlService.Fingerprint(f.Idp.Cert), first.Detail);
        Assert.Contains(log, e => e.Action == "sso.domain_verified" && e.Target == "ledger.test");
        Assert.True(log.Count(e => e.Action == "sso.updated") >= 2);
    }

    [Fact]
    public async Task Bad_metadata_is_refused()
    {
        async Task<string> Save(object body)
        {
            var res = await f.Owner.PutAsJsonAsync($"/v1/orgs/{f.OrgId}/sso", body);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
            return (await res.Json())["message"]!.GetValue<string>();
        }

        Assert.Contains("DTD", await Save(new
        {
            protocol = "saml", domains = new[] { "ledger.test" },
            metadata = "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///c:/windows/win.ini\">]>" + f.Idp.Metadata().Replace("Ledger", "&e;"),
        }));
        Assert.Contains("signing certificate", await Save(new
        {
            protocol = "saml", domains = new[] { "ledger.test" },
            metadata = System.Text.RegularExpressions.Regex.Replace(f.Idp.Metadata(), "<md:KeyDescriptor.*?</md:KeyDescriptor>", ""),
        }));
        Assert.Contains("cannot be read", await Save(new
        {
            protocol = "saml", domains = new[] { "ledger.test" },
            metadata = System.Text.RegularExpressions.Regex.Replace(f.Idp.Metadata(), "<ds:X509Certificate>.*?</ds:X509Certificate>", "<ds:X509Certificate>bm90IGEgY2VydA==</ds:X509Certificate>"),
        }));
        Assert.Contains("2048 bits", await Save(new
        {
            protocol = "saml", domains = new[] { "ledger.test" },
            metadata = f.Idp.Metadata().Replace(Convert.ToBase64String(f.Idp.Cert.RawData), Convert.ToBase64String(SmallCert().RawData)),
        }));
        Assert.Contains("HTTP-Redirect", await Save(new
        {
            protocol = "saml", domains = new[] { "ledger.test" },
            metadata = f.Idp.Metadata().Replace("bindings:HTTP-Redirect", "bindings:HTTP-Artifact"),
        }));
        Assert.Contains("Could not read", await Save(new { protocol = "saml", domains = new[] { "ledger.test" }, metadataUrl = "https://idp.test/missing" }));
    }

    private static X509Certificate2 SmallCert()
    {
        var rsa = RSA.Create(1024);
        return new CertificateRequest("CN=Weak", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    [Fact]
    public async Task A_response_signed_with_another_key_is_refused() =>
        await RefusedAsync(r => r with { SignWith = TestIdp.MakeCert("CN=Someone else") }, "did not check out");

    [Fact]
    public async Task An_unsigned_response_is_refused() =>
        await RefusedAsync(r => r with { Sign = "none" }, "Signature is invalid");

    [Fact]
    public async Task A_response_changed_after_signing_is_refused() =>
        await RefusedAsync(r => r, "did not check out", doc =>
        {
            var nameId = (XmlElement)doc.GetElementsByTagName("NameID", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;
            nameId.InnerText = "boss@ledger.test";
        });

    [Fact]
    public async Task Signature_wrapping_is_refused()
    {
        const string ns = "urn:oasis:names:tc:SAML:2.0:assertion";

        // Mallory has a genuine signed assertion for herself, and wraps a forged one for the boss around it.
        XmlElement Forged(XmlDocument doc, XmlElement genuine)
        {
            var evil = (XmlElement)genuine.CloneNode(true);
            evil.SetAttribute("ID", "_evil" + Guid.NewGuid().ToString("N"));
            foreach (XmlElement e in evil.GetElementsByTagName("NameID", ns)) e.InnerText = "boss@ledger.test";
            foreach (XmlElement e in evil.GetElementsByTagName("AttributeValue", ns)) if (e.InnerText.Contains('@')) e.InnerText = "boss@ledger.test";
            return evil;
        }

        // 1. The forged assertion in the Response; the genuine one hidden in Extensions.
        await RefusedAsync(r => r with { Email = "mallory@ledger.test" }, "did not check out", doc =>
        {
            var genuine = AssertionOf(doc);
            var evil = Forged(doc, genuine);
            foreach (var sig in evil.ChildNodes.OfType<XmlElement>().Where(e => e.LocalName == "Signature").ToList()) evil.RemoveChild(sig);
            var extensions = doc.CreateElement("samlp", "Extensions", "urn:oasis:names:tc:SAML:2.0:protocol");
            doc.DocumentElement!.ReplaceChild(evil, genuine);
            extensions.AppendChild(genuine);
            doc.DocumentElement.InsertAfter(extensions, doc.DocumentElement.FirstChild);
        });

        // 2. The forged assertion keeps the genuine signature, which still points at the genuine one, tucked inside it.
        await RefusedAsync(r => r with { Email = "mallory@ledger.test" }, "did not check out", doc =>
        {
            var genuine = AssertionOf(doc);
            var evil = Forged(doc, genuine);
            var signature = evil.ChildNodes.OfType<XmlElement>().Single(e => e.LocalName == "Signature");
            var obj = doc.CreateElement("ds", "Object", SignedXml.XmlDsigNamespaceUrl);
            doc.DocumentElement!.ReplaceChild(evil, genuine);
            obj.AppendChild(genuine);
            signature.AppendChild(obj);
        });

        // 3. Both assertions side by side.
        await RefusedAsync(r => r with { Email = "mallory@ledger.test" }, "exactly one", doc =>
        {
            var genuine = AssertionOf(doc);
            doc.DocumentElement!.InsertBefore(Forged(doc, genuine), genuine);
        });

        // 4. A forged assertion with the genuine one's ID.
        await RefusedAsync(r => r with { Email = "mallory@ledger.test" }, "did not check out", doc =>
        {
            var genuine = AssertionOf(doc);
            var evil = Forged(doc, genuine);
            evil.SetAttribute("ID", genuine.GetAttribute("ID"));
            var extensions = doc.CreateElement("samlp", "Extensions", "urn:oasis:names:tc:SAML:2.0:protocol");
            doc.DocumentElement!.ReplaceChild(evil, genuine);
            extensions.AppendChild(genuine);
            doc.DocumentElement.InsertAfter(extensions, doc.DocumentElement.FirstChild);
        });
    }

    [Fact]
    public async Task A_response_for_another_service_is_refused()
    {
        await RefusedAsync(r => r with { Audience = "https://billing.example.test/sp" }, "audience");
        await RefusedAsync(r => r with { Recipient = "https://billing.example.test/acs" }, "Recipient");
        await RefusedAsync(r => r with { Destination = "https://billing.example.test/acs" }, "Destination");
        await RefusedAsync(r => r with { Issuer = "https://other-idp.test" }, "Issuer");
    }

    [Fact]
    public async Task An_expired_or_early_response_is_refused()
    {
        await RefusedAsync(r => r with { NotBefore = DateTime.UtcNow.AddMinutes(-30), NotOnOrAfter = DateTime.UtcNow.AddMinutes(-10) }, "expired");
        await RefusedAsync(r => r with { NotBefore = DateTime.UtcNow.AddMinutes(10), NotOnOrAfter = DateTime.UtcNow.AddMinutes(20) }, "not yet valid");
    }

    [Fact]
    public async Task A_replayed_assertion_is_refused()
    {
        var b = NewBrowser();
        var authn = await StartAsync(b, "carol@ledger.test");
        var state = b.Cookies[SamlService.StateCookie];
        var response = Signed(GoodReply(authn) with { Email = "carol@ledger.test" }).OuterXml;
        Assert.Equal("/app", (await PostAsync(b, response)).Headers.Location!.ToString());

        // Someone who copied the response and this browser's cookie posts both again.
        var thief = NewBrowser();
        thief.Cookies[SamlService.StateCookie] = state;
        Assert.Contains("already used", ErrorOf(await PostAsync(thief, response)));
        await AssertSignedOutAsync(thief);

        // And from a browser that never started a sign-in.
        Assert.Contains("another browser", ErrorOf(await PostAsync(NewBrowser(), response)));
    }

    [Fact]
    public async Task A_response_to_an_unknown_request_is_refused()
    {
        await RefusedAsync(r => r with { InResponseTo = "_unknown" }, "does not answer");
        // Only the assertion (the signed part) answers another request.
        await RefusedAsync(r => r with { AssertionInResponseTo = "_unknown" }, "does not answer");
        // Sign-ins started at the identity provider are not accepted.
        await RefusedAsync(r => r with { OmitInResponseTo = true }, "started at the identity provider");
    }

    [Fact]
    public async Task An_address_outside_the_proved_domains_is_refused()
    {
        await RefusedAsync(r => r with { Email = "eve@elsewhere.test" }, "verified domains");
        await RefusedAsync(r => r with { Email = "eve@ledger.test.elsewhere.test" }, "verified domains");
    }

    [Fact]
    public async Task A_response_with_a_dtd_is_refused()
    {
        var b = NewBrowser();
        var authn = await StartAsync(b);
        var xml = Signed(GoodReply(authn)).OuterXml;
        var withDtd = "<!DOCTYPE r [<!ENTITY x \"boss@ledger.test\">]>" + xml;
        Assert.Contains("DTD", ErrorOf(await PostAsync(b, withDtd)));
        await AssertSignedOutAsync(b);
    }
}
