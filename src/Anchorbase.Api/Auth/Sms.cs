using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Infrastructure;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Auth;

public sealed record SmsMessage(string Id, string To, string Text, DateTime At);

/// <summary>Sends a text message. Anchorbase:Sms:Provider picks which: outbox (the default) or twilio.</summary>
public interface ISmsSender
{
    /// <summary>Its name, for the studio: outbox or twilio. Never its settings.</summary>
    string Name { get; }

    Task SendAsync(string to, string text, CancellationToken ct);
}

/// <summary>The provider could not send a message. The text is safe to show: it holds no secrets.</summary>
public sealed class SmsFailedException(string message) : Exception(message);

/// <summary>
/// Keeps text messages instead of sending them: in memory (the newest 100) and as files in a folder, and logged. For
/// local development and tests, like the email outbox.
/// </summary>
public sealed class SmsOutbox(IOptions<AnchorOptions> options, ILogger<SmsOutbox> log) : ISmsSender
{
    private readonly ConcurrentQueue<SmsMessage> _recent = new();

    public string Name => "outbox";

    /// <summary>The most recent messages, newest first.</summary>
    public IReadOnlyList<SmsMessage> Recent => _recent.Reverse().ToList();

    public async Task SendAsync(string to, string text, CancellationToken ct)
    {
        var message = new SmsMessage(Ids.New("sms"), to, text, Clock.Now());
        _recent.Enqueue(message);
        while (_recent.Count > 100) _recent.TryDequeue(out _);
        var folder = options.Value.Sms.OutboxFolder;
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, $"{message.At:yyyyMMdd-HHmmss}-{message.Id}.json"), JsonSerializer.Serialize(message, Json.Web), ct);
        }
        catch (IOException e)
        {
            log.LogWarning(e, "Could not write the text message to the outbox folder");
        }

        log.LogInformation("Text message to {To} (not sent: the SMS provider is the outbox; see {Folder})", PhoneNumbers.Mask(to), folder);
    }
}

/// <summary>
/// Sends text messages with Twilio's Messages API over HTTPS: the account SID and auth token sign the request, and the
/// message comes from a number or a messaging service. No SDK; one form POST per message.
/// </summary>
public sealed class TwilioSms(IHttpClientFactory http, IOptions<AnchorOptions> options) : ISmsSender
{
    public const string HttpClientName = "sms-twilio";

    public string Name => "twilio";

    private TwilioOptions O => options.Value.Sms.Twilio;

    public async Task SendAsync(string to, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(O.AccountSid) || string.IsNullOrWhiteSpace(O.AuthToken))
            throw new SmsFailedException("Twilio is not set up: Anchorbase:Sms:Twilio needs AccountSid and AuthToken.");
        if (string.IsNullOrWhiteSpace(O.From) && string.IsNullOrWhiteSpace(O.MessagingServiceSid))
            throw new SmsFailedException("Twilio is not set up: Anchorbase:Sms:Twilio needs From or MessagingServiceSid.");

        var form = new Dictionary<string, string> { ["To"] = to, ["Body"] = text };
        if (!string.IsNullOrWhiteSpace(O.MessagingServiceSid)) form["MessagingServiceSid"] = O.MessagingServiceSid.Trim();
        else form["From"] = O.From!.Trim();

        var url = $"{O.ApiBase.TrimEnd('/')}/2010-04-01/Accounts/{Uri.EscapeDataString(O.AccountSid.Trim())}/Messages.json";
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{O.AccountSid.Trim()}:{O.AuthToken}")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try { response = await http.CreateClient(HttpClientName).SendAsync(request, ct); }
        catch (HttpRequestException) { throw new SmsFailedException("Could not reach Twilio."); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new SmsFailedException("Twilio did not answer in time."); }

        using (response)
        {
            if (response.IsSuccessStatusCode) return;
            // Twilio's own error code and message say what went wrong (a bad number, a number not allowed to receive).
            string? detail = null;
            try
            {
                var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
                detail = body?["message"]?.GetValue<string>() is { } m ? $"{body["code"]}: {m}" : null;
            }
            catch (JsonException) { }

            throw new SmsFailedException($"Twilio answered {(int)response.StatusCode}" + (detail is null ? "." : $" ({detail})."));
        }
    }
}

/// <summary>Phone numbers in E.164: a plus, the country code, then the number, digits only, at most 15 of them.</summary>
public static class PhoneNumbers
{
    /// <summary>
    /// The number in E.164, from how people write it: spaces, dashes, dots and brackets go, a leading 00 becomes +, and
    /// a "(0)" after the country code is dropped. It must start with + (or 00) and a country code: "021 …" is refused.
    /// </summary>
    public static string Normalize(string? phone)
    {
        var text = (phone ?? "").Trim().Replace("(0)", "", StringComparison.Ordinal);
        var plus = text.StartsWith('+');
        var sb = new StringBuilder();
        foreach (var ch in plus ? text[1..] : text)
        {
            if (char.IsAsciiDigit(ch)) sb.Append(ch);
            else if (ch is not (' ' or '-' or '.' or '(' or ')' or '\u00a0')) throw Invalid();
        }

        var digits = sb.ToString();
        if (!plus)
        {
            if (!digits.StartsWith("00", StringComparison.Ordinal))
                throw new ApiError(422, "invalid_phone", "Give the phone number in international form, starting with + and the country code, e.g. +64 21 000 0000.");
            digits = digits[2..];
        }

        // E.164 allows at most 15 digits; no country code starts with 0; and no real number is shorter than 8 digits in all.
        if (digits.Length is < 8 or > 15 || digits[0] == '0') throw Invalid();
        return "+" + digits;
    }

    /// <summary>The number with all but the last two digits hidden, for logs.</summary>
    public static string Mask(string phone) => phone.Length <= 4 ? "***" : phone[..3] + new string('*', phone.Length - 5) + phone[^2..];

    private static ApiError Invalid() => new(422, "invalid_phone", "That is not a valid phone number. Give it in international form, e.g. +64 21 000 0000.");
}

public static class SmsServices
{
    /// <summary>The SMS providers, and the one Anchorbase:Sms:Provider picks.</summary>
    public static IServiceCollection AddSms(this IServiceCollection services)
    {
        services.AddSingleton<SmsOutbox>();
        services.AddSingleton<TwilioSms>();
        services.AddHttpClient(TwilioSms.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20));
        services.AddSingleton<ISmsSender>(sp => (sp.GetRequiredService<IOptions<AnchorOptions>>().Value.Sms.Provider ?? "").Trim().ToLowerInvariant() switch
        {
            "twilio" => sp.GetRequiredService<TwilioSms>(),
            "outbox" or "" => sp.GetRequiredService<SmsOutbox>(),
            var other => throw new InvalidOperationException($"Anchorbase:Sms:Provider is outbox or twilio, not '{other}'."),
        });
        return services;
    }
}
