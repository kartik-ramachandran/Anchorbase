using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Auth;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Anchorbase.Tests;

/// <summary>A host whose SMS outbox is its own and whose resend wait is off, so tests can ask for codes back to back.</summary>
public sealed class PhoneHost : IDisposable
{
    public TestHost Host { get; } = new();

    public PhoneHost()
    {
        Host.Settings["Anchorbase:Sms:OutboxFolder"] = Path.Combine(Host.StorageRoot, "sms");
        Host.Settings["Anchorbase:Sms:ResendSeconds"] = "0";
    }

    public void Dispose() => Host.Dispose();
}

/// <summary>App users who sign in by phone, with a six-digit code sent by text message.</summary>
public sealed class PhoneAuthTests(PhoneHost fixture) : IClassFixture<PhoneHost>
{
    private readonly TestHost host = fixture.Host;

    /// <summary>A billing app: invoices that each customer sees by their own phone number.</summary>
    private static async Task<TestHost.NewProject> BillingAsync(TestHost h, object? config = null)
    {
        var p = await h.CreateProjectAsync("Billing app");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "invoices", fields = new object[] { new { name = "customer_phone", type = "string" }, new { name = "total", type = "number" } },
        })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records", new { id = "inv1", data = new { customer_phone = "+64210000001", total = 120 } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records", new { id = "inv2", data = new { customer_phone = "+64210000002", total = 80 } })).EnsureSuccessStatusCode();
        var res = await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/auth-config", config ?? new
        {
            enabled = true, phoneSignIn = true, confirmEmail = false,
            rules = new object[] { new { table = "invoices", read = "all", readWhere = "customer_phone=eq.{user.phone}" } },
        });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return p;
    }

    private static HttpClient As(TestHost h, string token)
    {
        var c = h.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static string LastCode(TestHost h, string phone)
    {
        var text = h.Services.GetRequiredService<SmsOutbox>().Recent.First(m => m.To == phone).Text;
        Assert.Matches("^[0-9]{6} ", text);
        return text[..6];
    }

    private static Task<HttpResponseMessage> SendAsync(TestHost h, string projectId, string phone, bool? createUser = null) =>
        h.CreateClient().PostAsJsonAsync($"/v1/projects/{projectId}/auth/otp", new JsonObject { ["phone"] = phone, ["createUser"] = createUser ?? true });

    private static Task<HttpResponseMessage> VerifyAsync(TestHost h, string projectId, string phone, string token, string type = "sms") =>
        h.CreateClient().PostAsJsonAsync($"/v1/projects/{projectId}/auth/verify", new { type, phone, token });

    private static string Wrong(string code) => code == "000000" ? "111111" : "000000";

    [Fact]
    public async Task People_sign_up_and_sign_in_with_a_code_sent_by_text_message()
    {
        var p = await BillingAsync(host);
        var api = $"/v1/projects/{p.Id}";

        // Sign up: the code goes to the number in E.164, however it was written.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, p.Id, "+64 21 000 0001")).StatusCode);
        var code = LastCode(host, "+64210000001");
        var session = await (await VerifyAsync(host, p.Id, "+64210000001", code)).Json();
        Assert.NotNull(session["accessToken"]);
        var userId = session["user"]!["id"]!.GetValue<string>();
        Assert.Equal("+64210000001", session["user"]!["phone"]!.GetValue<string>());
        Assert.True(session["user"]!["phoneConfirmed"]!.GetValue<bool>());

        // A code works once.
        Assert.Equal(HttpStatusCode.Unauthorized, (await VerifyAsync(host, p.Id, "+64210000001", code)).StatusCode);

        // Policies see the number as {user.phone}: the customer reads their own invoice only.
        var asCustomer = As(host, session["accessToken"]!.GetValue<string>());
        var rows = (await (await asCustomer.GetAsync($"{api}/collections/invoices/records")).Json()).AsArray();
        Assert.Equal("inv1", Assert.Single(rows)!["id"]!.GetValue<string>());
        Assert.Equal("+64210000001", (await (await asCustomer.GetAsync($"{api}/auth/user")).Json())["phone"]!.GetValue<string>());

        // Signing in again, with the number written another way, reaches the same account.
        (await SendAsync(host, p.Id, "0064 (0)21-000-0001")).EnsureSuccessStatusCode();
        var again = await (await VerifyAsync(host, p.Id, "+64 21 000 0001", LastCode(host, "+64210000001"))).Json();
        Assert.Equal(userId, again["user"]!["id"]!.GetValue<string>());

        // Admins see the number on the user, and can search by it.
        var users = (await (await p.Owner.GetAsync($"{api}/app-users?search=210000001")).Json()).AsArray();
        Assert.Equal("+64210000001", Assert.Single(users)!["phone"]!.GetValue<string>());

        // Codes are kept only as salted hashes.
        host.WithDb(p.Id, db =>
        {
            var codes = db.AppPhoneCodes.Where(x => x.ProjectId == p.Id).ToList();
            Assert.Equal(2, codes.Count);
            Assert.All(codes, x => { Assert.Equal(64, x.CodeHash.Length); Assert.NotEqual(code, x.CodeHash); Assert.NotNull(x.UsedAt); });
        });
    }

    [Fact]
    public async Task A_wrong_code_is_refused_and_too_many_wrong_codes_end_it()
    {
        var p = await BillingAsync(host);
        const string phone = "+64210000003";

        (await SendAsync(host, p.Id, phone)).EnsureSuccessStatusCode();
        var code = LastCode(host, phone);
        var wrong = await VerifyAsync(host, p.Id, phone, Wrong(code));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("invalid_code", (await wrong.Json())["error"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await VerifyAsync(host, p.Id, phone, code)).StatusCode); // One slip is fine.

        // Five wrong tries and the code stops working, even the right one.
        (await SendAsync(host, p.Id, phone)).EnsureSuccessStatusCode();
        code = LastCode(host, phone);
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.BadRequest, (await VerifyAsync(host, p.Id, phone, Wrong(code))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await VerifyAsync(host, p.Id, phone, code)).StatusCode);

        // A new code replaces the one before it.
        (await SendAsync(host, p.Id, phone)).EnsureSuccessStatusCode();
        var first = LastCode(host, phone);
        (await SendAsync(host, p.Id, phone)).EnsureSuccessStatusCode();
        var second = LastCode(host, phone);
        if (first != second) Assert.Equal(HttpStatusCode.BadRequest, (await VerifyAsync(host, p.Id, phone, first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await VerifyAsync(host, p.Id, phone, second)).StatusCode);
    }

    [Fact]
    public async Task An_expired_code_does_not_work()
    {
        var p = await BillingAsync(host);
        const string phone = "+64210000004";
        (await SendAsync(host, p.Id, phone)).EnsureSuccessStatusCode();
        var code = LastCode(host, phone);
        host.WithDb(p.Id, db => db.AppPhoneCodes.Where(x => x.ProjectId == p.Id && x.Phone == phone)
            .ExecuteUpdate(x => x.SetProperty(c => c.ExpiresAt, DateTime.UtcNow.AddMinutes(-1))));
        Assert.Equal(HttpStatusCode.Unauthorized, (await VerifyAsync(host, p.Id, phone, code)).StatusCode);
    }

    [Fact]
    public async Task Phone_sign_in_is_off_until_the_project_turns_it_on()
    {
        var p = await BillingAsync(host, new { enabled = true });
        var api = $"/v1/projects/{p.Id}";
        var config = (await (await p.Owner.GetAsync($"{api}/auth-config")).Json())["config"]!;
        Assert.False(config["phoneSignIn"]!.GetValue<bool>());
        Assert.Equal("outbox", config["smsProvider"]!.GetValue<string>());
        Assert.False((await (await host.CreateClient().GetAsync($"{api}/auth/settings")).Json())["phone"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host, p.Id, "+64210000005")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await VerifyAsync(host, p.Id, "+64210000005", "123456")).StatusCode);
        Assert.DoesNotContain(host.Services.GetRequiredService<SmsOutbox>().Recent, m => m.To == "+64210000005");

        (await p.Owner.PutAsJsonAsync($"{api}/auth-config", new { phoneSignIn = true })).EnsureSuccessStatusCode();
        Assert.True((await (await host.CreateClient().GetAsync($"{api}/auth/settings")).Json())["phone"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, p.Id, "+64210000005")).StatusCode);
        Assert.Contains("auth.settings_changed", (await (await p.Owner.GetAsync($"{api}/audit?limit=100")).Json()).ToJsonString());
    }

    [Fact]
    public async Task Unknown_numbers_get_nothing_when_no_account_may_be_made_and_the_answer_is_the_same()
    {
        var p = await BillingAsync(host);
        var outbox = host.Services.GetRequiredService<SmsOutbox>();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, p.Id, "+64210000006", createUser: false)).StatusCode);
        Assert.DoesNotContain(outbox.Recent, m => m.To == "+64210000006");
        Assert.Equal(HttpStatusCode.Unauthorized, (await VerifyAsync(host, p.Id, "+64210000006", "123456")).StatusCode);

        (await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/auth-config", new { allowSignUp = false })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, p.Id, "+64210000007")).StatusCode);
        Assert.DoesNotContain(outbox.Recent, m => m.To == "+64210000007");
    }

    [Theory]
    [InlineData("+64 21 000 0000", "+64210000000")]
    [InlineData("+64-21-000-0000", "+64210000000")]
    [InlineData("0064 21 000 0000", "+64210000000")]
    [InlineData("+64 (0)21 000 0000", "+64210000000")]
    [InlineData(" +1 (555) 010-0000 ", "+15550100000")]
    [InlineData("+44.20.0000.0000", "+442000000000")]
    public void Numbers_are_normalised_to_e164(string given, string expected) => Assert.Equal(expected, PhoneNumbers.Normalize(given));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("021 000 0000")] // No country code.
    [InlineData("+0 21 000 0000")] // No country code starts with 0.
    [InlineData("+64 21")] // Too short.
    [InlineData("+64 21 000 0000 0000 0")] // Over 15 digits.
    [InlineData("+64 21 000 abcd")]
    [InlineData("+64 21 000 0000 ext 1")]
    [InlineData("++64210000000")]
    public void Invalid_numbers_are_refused(string? given)
    {
        var e = Assert.Throws<ApiError>(() => PhoneNumbers.Normalize(given));
        Assert.Equal(422, e.Status);
    }

    [Fact]
    public async Task The_api_refuses_an_invalid_number()
    {
        var p = await BillingAsync(host);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendAsync(host, p.Id, "021 000 0000")).StatusCode);
    }

    [Fact]
    public async Task A_signed_in_user_adds_a_phone_number_with_a_code()
    {
        var p = await BillingAsync(host, new
        {
            enabled = true, phoneSignIn = true, confirmEmail = false,
            rules = new object[] { new { table = "invoices", read = "all", readWhere = "customer_phone=eq.{user.phone}" } },
        });
        var api = $"/v1/projects/{p.Id}";
        var signup = await (await host.CreateClient().PostAsJsonAsync($"{api}/auth/signup", new { email = "accounts@customer.example", password = "a long and careful passphrase" })).Json();
        var me = As(host, signup["accessToken"]!.GetValue<string>());
        var userId = signup["user"]!["id"]!.GetValue<string>();
        Assert.Empty((await (await me.GetAsync($"{api}/collections/invoices/records")).Json()).AsArray()); // No number, no invoices.

        // The number is not saved until the code sent to it comes back, with the user's own token.
        var pending = await (await me.PutAsJsonAsync($"{api}/auth/user", new { phone = "+64 21 000 0002" })).Json();
        Assert.Null(pending["phone"]);
        var code = LastCode(host, "+64210000002");
        Assert.Equal(HttpStatusCode.Unauthorized, (await VerifyAsync(host, p.Id, "+64210000002", code, "phone_change")).StatusCode);
        var linked = await (await me.PostAsJsonAsync($"{api}/auth/verify", new { type = "phone_change", phone = "+64210000002", token = code })).Json();
        Assert.Equal("+64210000002", linked["user"]!["phone"]!.GetValue<string>());
        var rows = (await (await As(host, linked["accessToken"]!.GetValue<string>()).GetAsync($"{api}/collections/invoices/records")).Json()).AsArray();
        Assert.Equal("inv2", Assert.Single(rows)!["id"]!.GetValue<string>());

        // Now the number signs in to the same account.
        (await SendAsync(host, p.Id, "+64210000002")).EnsureSuccessStatusCode();
        var byPhone = await (await VerifyAsync(host, p.Id, "+64210000002", LastCode(host, "+64210000002"))).Json();
        Assert.Equal(userId, byPhone["user"]!["id"]!.GetValue<string>());

        // Nobody else can take it.
        var other = await (await host.CreateClient().PostAsJsonAsync($"{api}/auth/signup", new { email = "billing@other.example", password = "another long passphrase here" })).Json();
        var taken = await As(host, other["accessToken"]!.GetValue<string>()).PutAsJsonAsync($"{api}/auth/user", new { phone = "+64210000002" });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
    }

    [Fact]
    public async Task Sends_are_limited_per_number_and_per_address()
    {
        using var h = new TestHost();
        h.Settings["Anchorbase:Sms:OutboxFolder"] = Path.Combine(h.StorageRoot, "sms");
        h.Settings["Anchorbase:Sms:ResendSeconds"] = "0";
        h.Settings["Anchorbase:Sms:SendsPerPhonePerHour"] = "3";
        h.Settings["Anchorbase:Sms:SendsPerIpPerHour"] = "5";
        var p = await BillingAsync(h);

        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await SendAsync(h, p.Id, "+64210000010")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(h, p.Id, "+64210000010")).StatusCode);

        // Requests that sent nothing count too, so the limits say nothing about who has an account.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(h, p.Id, "+64210000011", createUser: false)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(h, p.Id, "+64210000012")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(h, p.Id, "+64210000013")).StatusCode); // Five from this address.
        Assert.DoesNotContain(h.Services.GetRequiredService<SmsOutbox>().Recent, m => m.To == "+64210000013");

        // And a wait between codes to one number.
        var sms = h.Services.GetRequiredService<IOptions<AnchorOptions>>().Value.Sms;
        sms.ResendSeconds = 60;
        sms.SendsPerIpPerHour = 100;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(h, p.Id, "+64210000014")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(h, p.Id, "+64210000014")).StatusCode);
    }

    // ---------------------------------------------------------------- Twilio

    /// <summary>Stands in for Twilio: keeps each request, and answers as told.</summary>
    private sealed class FakeTwilio : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Url, string? Auth, string Form)> Received = [];
        public HttpStatusCode Status = HttpStatusCode.Created;
        public string Answer = """{"sid":"SM00000000000000000000000000000000","status":"queued"}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Received.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), await request.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(Status) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") };
        }
    }

    private const string Sid = "AC00000000000000000000000000000000";
    private const string AuthToken = "test-auth-token-not-real";

    private static Dictionary<string, string> Form(string body) =>
        body.Split('&').Select(x => x.Split('=')).ToDictionary(x => Uri.UnescapeDataString(x[0]), x => Uri.UnescapeDataString(x[1].Replace('+', ' ')));

    [Fact]
    public async Task Twilio_sends_the_code_over_https_and_its_secrets_stay_on_the_server()
    {
        var twilio = new FakeTwilio();
        using var h = new TestHost { ExtraServices = s => s.AddHttpClient(TwilioSms.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => twilio) };
        h.Settings["Anchorbase:Sms:Provider"] = "twilio";
        h.Settings["Anchorbase:Sms:Twilio:AccountSid"] = Sid;
        h.Settings["Anchorbase:Sms:Twilio:AuthToken"] = AuthToken;
        h.Settings["Anchorbase:Sms:Twilio:From"] = "+15005550006";
        var p = await BillingAsync(h);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(h, p.Id, "+64 21 000 0009")).StatusCode);
        var sent = Assert.Single(twilio.Received);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal($"https://api.twilio.com/2010-04-01/Accounts/{Sid}/Messages.json", sent.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Sid}:{AuthToken}")), sent.Auth);
        var form = Form(sent.Form);
        Assert.Equal("+64210000009", form["To"]);
        Assert.Equal("+15005550006", form["From"]);
        Assert.False(form.ContainsKey("MessagingServiceSid"));
        Assert.Matches("^[0-9]{6} is your Billing app sign-in code", form["Body"]);
        Assert.Equal(HttpStatusCode.OK, (await VerifyAsync(h, p.Id, "+64210000009", form["Body"][..6])).StatusCode);
        Assert.Empty(h.Services.GetRequiredService<SmsOutbox>().Recent);

        // The studio learns which provider, never its settings.
        var config = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/auth-config")).Content.ReadAsStringAsync();
        Assert.Contains("\"smsProvider\":\"twilio\"", config);
        Assert.DoesNotContain(AuthToken, config);
        Assert.DoesNotContain(Sid, config);

        // Twilio refuses: the app hears it could not be sent, with Twilio's reason, and nothing secret.
        twilio.Status = HttpStatusCode.BadRequest;
        twilio.Answer = """{"code":21211,"message":"The 'To' number is not a valid phone number.","status":400}""";
        var failed = await SendAsync(h, p.Id, "+64210000008");
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        var text = await failed.Content.ReadAsStringAsync();
        Assert.Contains("21211", text);
        Assert.DoesNotContain(AuthToken, text);
        Assert.Equal(HttpStatusCode.Unauthorized, (await VerifyAsync(h, p.Id, "+64210000008", "123456")).StatusCode);
    }

    [Fact]
    public async Task Twilio_can_send_from_a_messaging_service()
    {
        var twilio = new FakeTwilio();
        var options = Options.Create(new AnchorOptions());
        options.Value.Sms.Twilio = new TwilioOptions { AccountSid = Sid, AuthToken = AuthToken, From = "+15005550006", MessagingServiceSid = "MG00000000000000000000000000000000" };
        var sender = new TwilioSms(new OneClient(twilio), options);

        await sender.SendAsync("+64210000000", "123456 is your code.", CancellationToken.None);
        var form = Form(Assert.Single(twilio.Received).Form);
        Assert.Equal("MG00000000000000000000000000000000", form["MessagingServiceSid"]);
        Assert.False(form.ContainsKey("From"));
        Assert.Equal("123456 is your code.", form["Body"]);

        options.Value.Sms.Twilio.AuthToken = null;
        await Assert.ThrowsAsync<SmsFailedException>(() => sender.SendAsync("+64210000000", "x", CancellationToken.None));
        Assert.Single(twilio.Received); // Nothing sent without credentials.
    }

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
