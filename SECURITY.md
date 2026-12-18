# Security

Anchorbase exists to keep business data safe from careless or hostile changes, so security problems in it matter.
Thank you for reporting them privately.

## Supported versions

Security fixes go into the latest release only. Upgrade to it before reporting, if you can, and check that the
problem is still there.

| Version | Fixed |
|---|---|
| The latest release | Yes |
| Anything older | No: upgrade |
| `main` between releases | Fixed on `main`, then released |

Rebuild or pull the image regularly as well. The image is built on Microsoft's .NET image, and that is how fixes to
.NET itself reach you.

## How to report

Do not open a public issue, discussion or pull request for a security problem.

Report it privately through GitHub: open the repository's **Security** tab, choose **Report a vulnerability**, and
fill in the form ([direct link](https://github.com/kartik-ramachandran/Anchorbase/security/advisories/new)). Only the
maintainers see it.

Please include:

- what an attacker can do, and what they need first (a project key, an agent key, a signed-in account, network access);
- the steps, requests or code that show it, the smallest you can make them;
- the version or commit, and whether it runs on PostgreSQL or SQLite;
- anything you know about a fix.

Leave out real keys, passwords and personal data. Test only against a deployment you run yourself.

## What to expect

- We confirm we have your report within 5 working days.
- We tell you whether we can reproduce it, and how serious we think it is, within 14 days.
- We work on a fix in a private security advisory and keep you posted there. You are welcome to review the fix.
- When the fix is released, we publish the advisory, ask GitHub for a CVE where one fits, and credit you unless you
  would rather not be named.
- We aim to release a fix within 90 days of the report, sooner for serious problems. If we need longer, we will
  say why and agree a date with you.

## What counts

Anything that breaks a promise Anchorbase makes. For example:

- a change to project data that skips permissions, approval or the audit log;
- a way to edit or rebuild the audit log that `GET /audit/verify` does not catch;
- one project, organisation or key reading or changing another's data;
- an agent key doing more than its grants allow;
- a way around the network guard (webhooks, functions and remote agents reaching private addresses when
  `AllowPrivateNetworkTargets` is off), or out of the edge function sandbox;
- weaknesses in sign-in, sessions, SSO, app user tokens, CSRF protection or file links;
- secrets showing up in logs, error messages or responses.

Some things are known limits, not vulnerabilities, and are described in the README's "Before you rely on it": for
example, someone with the database password can change rows directly. The audit check finds that change later; it
does not prevent it. The settings in `docker-compose.yml` are published on purpose and are for one machine only.
