# SAML single sign-on

An organisation can sign its people in to the studio through a SAML 2.0 identity provider instead of OpenID Connect.
Okta, Microsoft Entra ID, Google Workspace, OneLogin and AD FS all work. It uses the same rules as OpenID Connect: the
email domains must be proved with a DNS record, new people join with the default role, and single sign-on can be
required for everyone on those domains.

## Set it up

1. In the studio, open **Organisation → Single sign-on** and pick **SAML 2.0**. Only an owner can change these settings.
2. In your identity provider, add a SAML app with the values the studio shows:

   | Studio shows | Okta calls it | Entra ID calls it | Google calls it |
   |---|---|---|---|
   | Entity ID | Audience URI (SP Entity ID) | Identifier (Entity ID) | Entity ID |
   | ACS URL | Single sign-on URL | Reply URL | ACS URL |
   | Metadata URL | (not needed) | Upload metadata file, or enter the values | (not needed) |

   Send the person's email address as the NameID (format `emailAddress`) or as an attribute named `email`. Entra ID's
   default `emailaddress` claim works. A `displayName`, or `firstName` and `lastName`, becomes the person's name.
3. Back in the studio, give the provider's **metadata URL**, or paste its metadata XML (Google gives a file to download).
   Anchorbase reads the provider's entity ID, its sign-in URL (HTTP-Redirect binding) and its signing certificates.
4. Add your email domains, save, and prove each domain with the TXT record shown. Nobody signs in until a domain is proved.
5. Use **Test sign-in in a new tab**.

Each address has these paths, where `{org}` is the organisation's ID:

| Path | What it is |
|---|---|
| `/auth/saml/{org}` | This server's entity ID for the organisation |
| `/auth/saml/{org}/acs` | Where the provider posts its response (HTTP-POST) |
| `/auth/saml/{org}/metadata` | This server's metadata, for providers that read it |

Set `Anchorbase:PublicUrl` so these addresses do not change with the host name a request came in on.

### When the provider changes its certificate

Anchorbase trusts only the certificates it read from the metadata. When your provider adds a new signing certificate,
save the settings again: the metadata URL is read again on each save. Metadata that lists the old and the new
certificate keeps both working during the change. Every change is in the organisation's activity log, with the new
certificate's SHA-256 fingerprint.

## What is checked

A response signs someone in only if all of these hold. Anything else sends the browser back to the sign-in page with
the reason.

- **Started here.** The sign-in must start at Anchorbase (SP-initiated). The request ID is stored for ten minutes and
  works once. The response's `InResponseTo`, and the one in the signed assertion, must match it. Sign-ins started at the
  provider (IdP-initiated) are refused.
- **Same browser.** The browser that started the sign-in holds an encrypted cookie naming the request. It is
  `SameSite=None; Secure`, because the provider posts from its own site. Browsers accept that over https, or on localhost.
- **Signed by the provider.** The Response or the assertion must carry a valid XML signature by one of the configured
  certificates. A certificate sent inside the response is never used. Unsigned assertions are refused. RSA with SHA-256,
  SHA-384 or SHA-512 only, with exclusive canonicalization; SHA-1 is refused.
- **The signed element is the one read.** There must be exactly one assertion, directly in the Response, and the
  signature must point at that element (or at the Response itself). This stops signature-wrapping attacks.
- **For this organisation.** The issuer is the provider's entity ID; the audience is this organisation's entity ID; the
  `Recipient`, and the `Destination` when the provider sends one, are its ACS URL.
- **In date.** `NotBefore` and `NotOnOrAfter`, on the conditions and on the subject confirmation, with two minutes of
  allowance for clock differences.
- **Once.** Each assertion ID is stored until it expires, in the control plane, so a response cannot be used twice, on
  any server.
- **No DTDs.** Responses and metadata with a DTD are refused, so no entities are expanded and no external files are read.
- **A proved domain.** The email address must be on one of the domains the organisation proved with DNS, exactly as for
  OpenID Connect.

## Not supported

- Sign-ins started at the identity provider (IdP-initiated).
- Encrypted assertions. Use https; the assertion is signed either way.
- Signed requests (`AuthnRequestsSigned` is false). Providers that require them do not work yet.
- Single logout.
- Refreshing the metadata on a schedule. Save the settings again to read it.

Anchorbase uses the [ITfoxtec.Identity.Saml2](https://github.com/ITfoxtec/ITfoxtec.Identity.Saml2) library
(BSD-3-Clause) to read and check SAML messages.
