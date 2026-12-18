using DnsClient;

namespace Anchorbase.Api.Accounts;

/// <summary>
/// Reads TXT records, to check that an organisation controls an email domain before its identity provider may sign in
/// people on it. Without that check, anyone could set up single sign-on for someone else's domain and sign in as them.
/// Tests replace this with a fake.
/// </summary>
public class DomainTxtLookup
{
    private static readonly LookupClient Client = new(new LookupClientOptions { UseCache = false, Timeout = TimeSpan.FromSeconds(5), Retries = 1 });

    public virtual async Task<IReadOnlyList<string>> TxtAsync(string name, CancellationToken ct)
    {
        try
        {
            var result = await Client.QueryAsync(name, QueryType.TXT, cancellationToken: ct);
            return result.Answers.TxtRecords().SelectMany(r => r.Text).ToList();
        }
        catch (DnsResponseException)
        {
            return [];
        }
    }
}

/// <summary>The record an organisation adds to prove it controls a domain.</summary>
public static class DomainProof
{
    public static string RecordName(string domain) => $"_anchorbase.{domain}";

    public static string RecordValue(string token) => $"anchorbase-domain-verification={token}";
}
