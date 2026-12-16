using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommandLine;
using lotus2mqtt.LotusApi;
using lotus2mqtt.Mqtt;
using Microsoft.Extensions.Logging;
using MQTTnet;

namespace lotus2mqtt.Commands;

[Verb("run", true)]
public class RunCommand : BaseCommand
{
    [Option('i', "interval", Default = 10, HelpText = "polling interval")]
    public int Intervall { get; set; }

    // Home Assistant add-on: comfort commands (climate, seat heating, steering-wheel heating)
    // are on only with the add-on option allow_climate; raw commands are removed.
    private static readonly bool EnableComfort = Environment.GetEnvironmentVariable("LOTUS_ALLOW_CLIMATE") == "true";
    // Charge limit (50-100 %) only with the add-on option allow_charge_limit. Command from
    // Nucu1973/ha-lotus2mqtt-addon, tested on an Eletre 13 Dec 2026. No charging start/stop.
    private static readonly bool EnableChargeLimit = Environment.GetEnvironmentVariable("LOTUS_ALLOW_CHARGE_LIMIT") == "true";
    // Charging start/stop only with the add-on option allow_charging (Dave, 16 Dec 2026). Same source;
    // tested on an Eletre 16 Dec 2026 (start and stop both work).
    private static readonly bool EnableCharging = Environment.GetEnvironmentVariable("LOTUS_ALLOW_CHARGING") == "true";
    private static readonly bool EnableCommands = EnableComfort || EnableChargeLimit || EnableCharging;

    // Calls to the Lotus cloud are made one at a time: the poll loop and the
    // MQTT commands share one HttpClient whose token header can change.
    private readonly SemaphoreSlim _api = new(1, 1);
    private string[] _cars = [];
    private IMqttClient? _mqtt;
    private string _userId = "";

    // Commands go to the car one at a time, with a pause in between.
    private static readonly TimeSpan CommandGap = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim _commands = new(1, 1);
    private DateTimeOffset _lastCommand = DateTimeOffset.MinValue;
    private readonly ConcurrentDictionary<string, long> _latest = new();
    private long _commandNumber;

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        await InitAsync(cancellationToken);
        if (!await CheckTokenAsync(cancellationToken))
        {
            Log.LogError("Token expired - please run configure");
            return -1;
        }
        if (!await CheckAccessTokenAsync(cancellationToken))
        {
            await GetAuthTokenAsync(cancellationToken);
        }
        if (!await CheckAccessTokenAsync(cancellationToken))
        {
            Log.LogError("AccessToken expired - please run configure");
            return -2;
        }

        if (Config.Account.UserId is null)
        {
            Log.LogError("UserId missing - please run configure");
            return -3;
        }
        string userId = Config.Account.UserId;
        _userId = userId;

        _cars = await GetCarsAsync(cancellationToken);
        foreach (var car in _cars)
        {
            await TrySelectVehicleAsync(car, cancellationToken);
        }
        using var mqtt = await ConnectMqttAsync(cancellationToken);
        _mqtt = mqtt;

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Intervall));
            var failures = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                foreach (var car in _cars)
                {
                    await _api.WaitAsync(cancellationToken);
                    try
                    {
                        await CallWithRecoveryAsync(car, async () => { await PublishStatusAsync(car, userId, mqtt, cancellationToken); }, cancellationToken);
                        failures = 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // One failed poll no longer stops the program; after 12 failures
                        // in a row it does, so Docker restarts it with a fresh login.
                        failures++;
                        Log.LogError(ex, "status poll failed ({Failures} in a row)", failures);
                        if (failures >= 12) return -4;
                    }
                    finally
                    {
                        _api.Release();
                    }
                }
                await timer.WaitForNextTickAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            //ignore
        }
        return 0;
    }

    /// <summary>
    /// Runs a cloud call and repairs the two known session problems once:
    /// an expired access token (1402) and "Current vehicle is not in use".
    /// </summary>
    private async Task CallWithRecoveryAsync(string vin, Func<Task> call, CancellationToken cancellationToken)
    {
        try
        {
            await call();
        }
        catch (EcloudHttpException ex) when (ex.Response?.Code == "1402")
        {
            Log.LogWarning("access token expired - requesting a new one");
            await GetAuthTokenAsync(cancellationToken);
            EcloudClient.SetToken(Config.Account.AccessToken);
            await call();
        }
        catch (EcloudHttpException ex) when (IsVehicleNotInUse(ex))
        {
            Log.LogWarning("vehicle not in use - selecting it again");
            await TrySelectVehicleAsync(vin, cancellationToken);
            await call();
        }
    }

    private static bool IsVehicleNotInUse(EcloudHttpException ex)
    {
        var code = ex.Response?.Code;
        return code == "8006" || code == "4038"
               || ex.Message.Contains("not in use", StringComparison.OrdinalIgnoreCase);
    }

    private async Task TrySelectVehicleAsync(string vin, CancellationToken cancellationToken)
    {
        if (String.IsNullOrEmpty(Config.Account.AccessToken)) return;
        try
        {
            await EcloudClient.SelectVehicleAsync(vin, Config.Account.AccessToken, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.LogWarning(ex, "selecting vehicle failed");
        }
    }

    private async Task<JsonObject?> PublishStatusAsync(string vin, string userId, IMqttClient mqtt, CancellationToken cancellationToken)
    {
        var status = await EcloudClient.GetVehicleStatusAsync(vin, userId, cancellationToken);
        await PublishAsync(mqtt, $"lotus/{vin}", status.VehicleStatus, cancellationToken);

        var soc = await EcloudClient.GetVehicleStatusSocAsync(vin, cancellationToken);
        var message = new MqttApplicationMessageBuilder()
            .WithTopic($"lotus/{vin}/soc/soc")
            .WithPayload(soc.Soc)
            .Build();
        await mqtt.PublishAsync(message, cancellationToken);
        message = new MqttApplicationMessageBuilder()
            .WithTopic($"lotus/{vin}/soc/socTime")
            .WithPayload(soc.SocTime)
            .Build();
        await mqtt.PublishAsync(message, cancellationToken);
        return status.VehicleStatus;
    }

    private async Task PublishAsync(IMqttClient mqtt, string topic, JsonNode? node, CancellationToken cancellationToken)
    {
        string? payload = null;
        if (node is not null)
        {
            switch (node.GetValueKind())
            {
                case JsonValueKind.Object:
                    var json = node.AsObject();
                    foreach (var property in json)
                    {
                        await PublishAsync(mqtt, $"{topic}/{property.Key}", property.Value, cancellationToken);
                    }

                    return;
                case JsonValueKind.String:
                    payload = node.GetValue<string>();
                    break;
                case JsonValueKind.Number:
                case JsonValueKind.Array:
                    payload = node.ToJsonString();
                    break;
                case JsonValueKind.True:
                case JsonValueKind.False:
                    payload = node.GetValue<bool>().ToString().ToLower();
                    break;
                case JsonValueKind.Null:
                    payload = null;
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .Build();
        await mqtt.PublishAsync(message, cancellationToken);
    }

    // ---- remote commands --------------------------------------------------
    //
    // lotus/<vin>/cmd/steering_wheel_heat   ON | OFF
    // lotus/<vin>/cmd/seat_heat_driver      0 | 1 | 2 | 3
    // lotus/<vin>/cmd/seat_heat_passenger   0 | 1 | 2 | 3
    // lotus/<vin>/cmd/climate               OFF | ON | 16-28 (target temperature, ON = 22 °C)
    // lotus/<vin>/cmd/charge_limit          50-100 (percent; option allow_charge_limit)
    // lotus/<vin>/cmd/charging              START | STOP (option allow_charging)
    // lotus/<vin>/cmd/raw                   full JSON body for remote-control/vehicle/telematics
    //                                       (timestamp, timeStamp and userId are filled in when missing);
    //                                       (removed in the Home Assistant add-on: always refused)
    //
    // The cloud's answer goes to lotus/<vin>/cmd_result. "success" there only means the
    // cloud accepted the request; whether the car acted shows in the status fields
    // (preClimateActive, steerWhlHeatingSts, drvHeatSts, passHeatingSts), which are
    // published again 20, 50 and 90 seconds after a command.
    // Retained messages are ignored, so a command can never fire again after a restart.
    // No command is sent while the car is in use: the engine state is read first and
    // must be engine_off. A remote command does reach a car that is being driven.
    // Commands are sent one at a time, 15 seconds apart. A car that was asleep can lose
    // the command that woke it up: when the status still shows the old state after
    // 90 seconds, the command is sent once more (cmd_result then carries "again").

    private async Task OnMessageAsync(string topic, string payload, CancellationToken cancellationToken)
    {
        var parts = topic.Split('/');
        if (parts.Length != 4 || parts[0] != "lotus" || parts[2] != "cmd") return;
        var vin = parts[1];
        var name = parts[3];
        if (!_cars.Contains(vin))
        {
            Log.LogWarning("command for unknown vin ignored");
            return;
        }

        // A newer command on the same topic takes away this one's second try.
        var number = Interlocked.Increment(ref _commandNumber);
        _latest[topic] = number;

        var expected = ExpectedStatus(name, payload);
        var (sent, before) = await ExecuteAsync(vin, name, payload, expected?.Field, false, cancellationToken);
        if (!sent) return;

        var seen = await WatchAsync(vin, expected, cancellationToken);
        if (expected is null || seen == expected.Value.State) return;

        // Send it once more only when the status still shows exactly what it showed
        // before the command: then the car did nothing. A different value means
        // somebody else is operating the car, and that is left alone.
        if (before is null || seen != before) return;
        if (!_latest.TryGetValue(topic, out var latest) || latest != number) return;
        Log.LogWarning("command {Name} {Payload} does not show in the status - sending it once more", name, payload);
        (sent, _) = await ExecuteAsync(vin, name, payload, expected.Value.Field, true, cancellationToken);
        if (sent) await WatchAsync(vin, expected, cancellationToken);
    }

    /// <summary>
    /// Sends one command and publishes the answer to cmd_result. Returns whether the
    /// cloud accepted it, and what the status field named in <paramref name="field"/>
    /// showed just before.
    /// </summary>
    private async Task<(bool Sent, string? Before)> ExecuteAsync(string vin, string name, string payload, string? field, bool again, CancellationToken cancellationToken)
    {
        var result = new JsonObject
        {
            ["command"] = name,
            ["payload"] = payload,
            ["time"] = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture),
        };
        if (again) result["again"] = true;
        var sent = false;
        string? before = null;
        try
        {
            var rawRefused = name == "raw";
            var groupOff = name == "charge_limit" ? !EnableChargeLimit : name == "charging" ? !EnableCharging : !EnableComfort;
            var body = rawRefused || groupOff ? null : BuildCommand(name, payload);
            if (body is null)
            {
                result["success"] = false;
                result["message"] = rawRefused
                    ? "raw commands are removed in the Home Assistant add-on"
                    : groupOff
                        ? (name == "charge_limit" ? "charge limit is off (add-on option allow_charge_limit)" : name == "charging" ? "charging start/stop is off (add-on option allow_charging)" : "comfort commands are off (add-on option allow_climate)")
                        : "unknown command or payload";
            }
            else
            {
                await _commands.WaitAsync(cancellationToken);
                try
                {
                    var pause = _lastCommand + CommandGap - DateTimeOffset.UtcNow;
                    if (pause > TimeSpan.Zero) await Task.Delay(pause, cancellationToken);

                    await _api.WaitAsync(cancellationToken);
                    try
                    {
                        await TrySelectVehicleAsync(vin, cancellationToken);
                        JsonObject? status = null;
                        await CallWithRecoveryAsync(vin, async () => status = await GetStatusAsync(vin, cancellationToken), cancellationToken);
                        var engine = EngineStatus(status);
                        if (field is not null) before = ClimateField(status, field);
                        if (engine != "engine_off")
                        {
                            result["success"] = false;
                            result["code"] = "in_use";
                            result["message"] = "vehicle is not parked with the engine off (" + (engine ?? "unknown") + ") - command not sent";
                        }
                        else
                        {
                            JsonNode? data = null;
                            await CallWithRecoveryAsync(vin, async () => data = await SendWithRetryAsync(vin, body, cancellationToken), cancellationToken);
                            _lastCommand = DateTimeOffset.UtcNow;
                            result["success"] = true;
                            result["data"] = data?.DeepClone();
                            sent = true;
                        }
                    }
                    finally
                    {
                        _api.Release();
                    }
                }
                finally
                {
                    _commands.Release();
                }
                result["request"] = body.DeepClone();
            }
        }
        catch (EcloudHttpException ex)
        {
            result["success"] = false;
            result["code"] = ex.Response?.Code;
            result["message"] = ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result["success"] = false;
            result["message"] = ex.Message;
        }

        if (result["request"] is JsonObject req) req.Remove("userId");
        Log.LogWarning("command {Name} {Payload} -> {Result}", name, payload, result["success"]);
        if (_mqtt is not null)
        {
            var answer = new MqttApplicationMessageBuilder()
                .WithTopic($"lotus/{vin}/cmd_result")
                .WithPayload(result.ToJsonString())
                .Build();
            await _mqtt.PublishAsync(answer, cancellationToken);
        }
        return (sent, before);
    }

    /// <summary>
    /// Publishes the status again 20, 50 and 90 seconds after a command, so its effect
    /// shows soon. Returns the last value seen for the expected field and stops as soon
    /// as that is the expected one.
    /// </summary>
    private async Task<string?> WatchAsync(string vin, (string Field, string State)? expected, CancellationToken cancellationToken)
    {
        string? seen = null;
        foreach (var delay in new[] { 20, 30, 40 })
        {
            await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken);
            var status = await PollNowAsync(vin, cancellationToken);
            if (expected is null) continue;
            seen = ClimateField(status, expected.Value.Field) ?? seen;
            if (seen == expected.Value.State) break;
        }
        return seen;
    }

    // The status field that shows a command was carried out, and the value it then has.
    // Null when the status has no field for it.
    private static (string Field, string State)? ExpectedStatus(string name, string payload)
    {
        switch (name)
        {
            case "steering_wheel_heat":
            {
                var on = payload.Equals("ON", StringComparison.OrdinalIgnoreCase) || payload == "1";
                var off = payload.Equals("OFF", StringComparison.OrdinalIgnoreCase) || payload == "0";
                if (!on && !off) return null;
                return ("steerWhlHeatingSts", on ? "1" : "2");
            }
            case "seat_heat_driver":
            case "seat_heat_passenger":
            {
                if (!int.TryParse(payload, out var level) || level < 0 || level > 3) return null;
                return (name == "seat_heat_driver" ? "drvHeatSts" : "passHeatingSts", level.ToString(CultureInfo.InvariantCulture));
            }
            case "climate":
            {
                var off = payload.Equals("OFF", StringComparison.OrdinalIgnoreCase) || payload == "0";
                return ("preClimateActive", off ? "false" : "true");
            }
            default:
                return null;
        }
    }

    private async Task<JsonObject?> GetStatusAsync(string vin, CancellationToken cancellationToken)
    {
        var status = await EcloudClient.GetVehicleStatusAsync(vin, _userId, cancellationToken);
        return status.VehicleStatus;
    }

    private static string? EngineStatus(JsonObject? status)
    {
        var basic = status?["basicVehicleStatus"] as JsonObject;
        return basic?["engineStatus"]?.ToString();
    }

    private static string? ClimateField(JsonObject? status, string field)
    {
        var additional = status?["additionalVehicleStatus"] as JsonObject;
        var climate = additional?["climateStatus"] as JsonObject;
        return climate?[field]?.ToString();
    }

    private async Task<JsonObject?> PollNowAsync(string vin, CancellationToken cancellationToken)
    {
        var mqtt = _mqtt;
        if (mqtt is null) return null;
        JsonObject? status = null;
        await _api.WaitAsync(cancellationToken);
        try
        {
            await CallWithRecoveryAsync(vin, async () => status = await PublishStatusAsync(vin, _userId, mqtt, cancellationToken), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.LogError(ex, "extra status poll failed");
        }
        finally
        {
            _api.Release();
        }
        return status;
    }

    /// <summary>
    /// Code 8070 means the car is still busy with the previous command: wait and
    /// try again, for half a minute at most.
    /// </summary>
    private async Task<JsonNode?> SendWithRetryAsync(string vin, JsonObject body, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            Stamp(body);
            try
            {
                return await EcloudClient.SendTelematicsAsync(vin, body, cancellationToken);
            }
            catch (EcloudHttpException ex) when (ex.Response?.Code == "8070" && attempt < 6)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
    }

    private void Stamp(JsonObject body)
    {
        var now = DateTimeOffset.Now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        if (body.ContainsKey("timeStamp")) body["timeStamp"] = now;
        else body["timestamp"] = now;
        if (!body.ContainsKey("userId")) body["userId"] = Config.Account.UserId;
    }

    // operationScheduling.duration of a start command, in units of 10 seconds: on an
    // Eletre 36 ran for about 6 minutes and 90 for about 15. 240 is the 40 minutes the
    // Lotus app itself offers for climate, seat and steering wheel.
    private const int RunDuration = 240;

    private static JsonObject? BuildCommand(string name, string payload)
    {
        switch (name)
        {
            case "raw":
                return null; // removed in the add-on: arbitrary telematics requests are too risky
            case "steering_wheel_heat":
            {
                var on = payload.Equals("ON", StringComparison.OrdinalIgnoreCase) || payload == "1";
                var off = payload.Equals("OFF", StringComparison.OrdinalIgnoreCase) || payload == "0";
                if (!on && !off) return null;
                return Rce2(on ? "start" : "stop", on ? RunDuration : 0, ("rce.heat", "steering_wheel"));
            }
            case "climate":
            {
                // OFF, or a target temperature (16-28 degrees C, ON = 22).
                if (payload.Equals("OFF", StringComparison.OrdinalIgnoreCase) || payload == "0")
                {
                    return Rce2("stop", 0, ("rce.conditioner", "1"), ("rce.temp", "22.0"));
                }
                var temp = 22.0;
                if (!payload.Equals("ON", StringComparison.OrdinalIgnoreCase)
                    && !double.TryParse(payload.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out temp))
                {
                    return null;
                }
                if (temp < 16 || temp > 28) return null;
                temp = Math.Round(temp * 2) / 2;
                return Rce2("start", RunDuration, ("rce.conditioner", "1"), ("rce.temp", temp.ToString("0.0", CultureInfo.InvariantCulture)));
            }
            case "seat_heat_driver":
            case "seat_heat_passenger":
            {
                if (!int.TryParse(payload, out var level) || level < 0 || level > 3) return null;
                var seat = name == "seat_heat_driver" ? "front-left" : "front-right";
                return Rce2(level > 0 ? "start" : "stop", RunDuration, ("rce.level", level.ToString(CultureInfo.InvariantCulture)), ("rce.heat", seat));
            }
            case "charge_limit":
            {
                // 50-100 %, sent as tenths of a percent with rcs operation 4.
                if (!int.TryParse(payload, out var percent) || percent < 50 || percent > 100) return null;
                return Service("rcs", "start", 6, ("soc", (percent * 10).ToString(CultureInfo.InvariantCulture)), ("operation", "4"), ("rcs.setting", "1"));
            }
            case "charging":
            {
                // START / STOP (also ON / OFF, 1 / 0).
                var start = payload.Equals("START", StringComparison.OrdinalIgnoreCase) || payload.Equals("ON", StringComparison.OrdinalIgnoreCase) || payload == "1";
                var stop = payload.Equals("STOP", StringComparison.OrdinalIgnoreCase) || payload.Equals("OFF", StringComparison.OrdinalIgnoreCase) || payload == "0";
                if (!start && !stop) return null;
                return start
                    ? Service("rcs", "start", 6, ("operation", "1"), ("rcs.restart", "1"))
                    : Service("rcs", "stop", 6, ("operation", "0"), ("rcs.terminate", "1"));
            }
            default:
                return null;
        }
    }

    private static JsonObject Rce2(string command, int duration, params (string Key, string Value)[] parameters)
        => Service("RCE_2", command, duration, parameters);

    private static JsonObject Service(string serviceId, string command, int duration, params (string Key, string Value)[] parameters)
    {
        var list = new JsonArray();
        foreach (var (key, value) in parameters)
        {
            list.Add(new JsonObject { ["key"] = key, ["value"] = value });
        }
        return new JsonObject
        {
            ["command"] = command,
            ["creator"] = "tc",
            ["operationScheduling"] = new JsonObject
            {
                ["duration"] = duration,
                ["interval"] = 0,
                ["occurs"] = 1,
                ["recurrentOperation"] = false,
            },
            ["serviceId"] = serviceId,
            ["serviceParameters"] = list,
        };
    }

    private async Task<string[]> GetCarsAsync(CancellationToken cancellationToken)
    {
        var cars = await LotusClient.GetControlCars(cancellationToken);
        return cars.Select(x => x.VIN).Where(x => x is not null).OfType<string>().ToArray();
    }

    private async Task<IMqttClient> ConnectMqttAsync(CancellationToken cancellationToken)
    {
        var factory = new MqttClientFactory(new MqttLogger(LoggerFactory));
        var client = factory.CreateMqttClient();
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(Config.Mqtt.Host, Config.Mqtt.Port)
            .WithTlsOptions(new MqttClientTlsOptions { UseTls = Config.Mqtt.UseTls });
        if (!String.IsNullOrEmpty(Config.Mqtt.Username) && !String.IsNullOrEmpty(Config.Mqtt.Password))
        {
            builder = builder.WithCredentials(Config.Mqtt.Username, Config.Mqtt.Password);
        }

        var subscribe = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter("lotus/+/cmd/+")
            .Build();

        client.DisconnectedAsync += async e =>
        {
            if (e.ClientWasConnected)
            {
                if (cancellationToken.IsCancellationRequested) return;
                await client.ConnectAsync(client.Options, cancellationToken);
                // A reconnect starts a clean session, so subscribe again.
                if (EnableCommands) await client.SubscribeAsync(subscribe, cancellationToken);
            }
        };

        client.ApplicationMessageReceivedAsync += e =>
        {
            // Copy topic and payload now: the message buffer is not ours after this handler returns.
            var msg = e.ApplicationMessage;
            if (!EnableCommands || msg.Retain) return Task.CompletedTask;
            var topic = msg.Topic;
            var payload = (msg.ConvertPayloadToString() ?? "").Trim();
            // Handled off the receive loop, so a slow cloud call cannot block MQTT.
            _ = Task.Run(async () =>
            {
                try
                {
                    await OnMessageAsync(topic, payload, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.LogError(ex, "handling command failed");
                }
            }, cancellationToken);
            return Task.CompletedTask;
        };

        await client.ConnectAsync(builder.Build(), cancellationToken);
        if (!EnableCommands)
        {
            Log.LogWarning("read-only: remote commands are off (allow_climate, allow_charge_limit and allow_charging are false)");
            return client;
        }
        var subscribed = await client.SubscribeAsync(subscribe, cancellationToken);
        foreach (var item in subscribed.Items)
        {
            Log.LogWarning("subscribed to {Topic}: {Result}", item.TopicFilter.Topic, item.ResultCode);
        }
        return client;
    }
}
