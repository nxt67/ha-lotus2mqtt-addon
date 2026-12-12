using System.Text.Json;
using CommandLine;
using lotus2mqtt.LotusApi;
using Microsoft.Extensions.Logging;

namespace lotus2mqtt.Commands;

/// <summary>
/// Sign-in without a terminal, for the Home Assistant add-on.
/// Step 1: email + captcha result given -> Lotus emails a code (marker file written).
/// Step 2: code given -> sign in and keep the tokens in the config file.
/// Exit codes: 0 signed in, 10 waiting for the emailed code, 11 waiting for a captcha.
/// </summary>
[Verb("headless-login", HelpText = "sign in without prompts (add-on)")]
public class HeadlessLoginCommand : BaseCommand
{
    [Option("email")] public string? Email { get; set; }
    [Option("captcha")] public string? Captcha { get; set; }
    [Option("code")] public string? Code { get; set; }
    [Option("state")] public string StateFile { get; set; } = "/data/code_sent";

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        await InitAsync(cancellationToken);

        if (await CheckTokenAsync(cancellationToken))
        {
            if (!await CheckAccessTokenAsync(cancellationToken))
                await GetAuthTokenAsync(cancellationToken);
            File.Delete(StateFile);
            Console.WriteLine("lotus2mqtt: signed in to Lotus");
            return 0;
        }

        if (String.IsNullOrWhiteSpace(Email))
        {
            Console.WriteLine("lotus2mqtt: set 'email' in the add-on configuration");
            return 11;
        }

        if (File.Exists(StateFile) && !String.IsNullOrWhiteSpace(Code))
        {
            try
            {
                var response = await LotusClient.LoginAsync(new LoginRequest { Email = Email.Trim(), Code = Code.Trim() }, cancellationToken);
                LotusClient.SetToken(response.Token);
                Config.Account.Email = response.Email;
                Config.Account.Token = response.Token;
                await SaveConfigAsync(cancellationToken);
                await GetAuthTokenAsync(cancellationToken);
                File.Delete(StateFile);
                Console.WriteLine("lotus2mqtt: signed in to Lotus. You can now clear 'captcha' and 'code' in the add-on configuration.");
                return 0;
            }
            catch (LotusHttpException ex)
            {
                File.Delete(StateFile);
                Console.WriteLine($"lotus2mqtt: the code was not accepted ({ex.Message}). Solve a new captcha and try again.");
                return 11;
            }
        }

        if (File.Exists(StateFile))
        {
            Console.WriteLine("lotus2mqtt: a code was emailed to you. Put it in 'code' in the add-on configuration and restart the add-on.");
            return 10;
        }

        GeetestCaptchaResult? geetest = null;
        if (!String.IsNullOrWhiteSpace(Captcha))
        {
            try { geetest = JsonSerializer.Deserialize<GeetestCaptchaResult>(Captcha.Trim()); }
            catch (JsonException) { geetest = null; }
        }
        if (geetest?.LotNumber is null)
        {
            Console.WriteLine("lotus2mqtt: open https://zivillian.github.io/lotus2mqtt/ , solve the captcha, paste the result into 'captcha' in the add-on configuration (leave 'code' empty) and restart the add-on.");
            return 11;
        }

        await LotusClient.GetCaptchaAsync(new GetCaptchaRequest
        {
            Email = Email.Trim(),
            CaptchaOutput = geetest.CaptchaOutput,
            GenTime = geetest.GenTime,
            LotNumber = geetest.LotNumber,
            PassToken = geetest.PassToken,
        }, cancellationToken);
        await File.WriteAllTextAsync(StateFile, DateTimeOffset.Now.ToString("o"), cancellationToken);
        Console.WriteLine("lotus2mqtt: Lotus has emailed you a code. Put it in 'code' in the add-on configuration and restart the add-on.");
        return 10;
    }
}
