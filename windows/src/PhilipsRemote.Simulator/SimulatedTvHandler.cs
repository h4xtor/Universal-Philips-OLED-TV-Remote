using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhilipsRemote.Simulator;

/// <summary>
/// Efterligner et Philips-TV's JointSpace v6-svar, så klientlogikken kan testes
/// uden fysisk TV. Injiceres som HttpMessageHandler i JointSpaceClient.
/// Kræver Digest-challenge på HTTPS-kald (som et rigtigt TV efter parring),
/// og simulerer PIN-parring med PIN-koden i <see cref="ExpectedPin"/>.
/// </summary>
public sealed class SimulatedTvHandler : HttpMessageHandler
{
    // ---- Simuleret TV-tilstand ----
    public bool IsOn { get; set; } = true;
    public int Volume { get; set; } = 25;
    public bool Muted { get; set; }
    public int CurrentChannelCcid { get; set; } = 101;
    public string? LastKey { get; private set; }
    public string? LastLaunchUri { get; private set; }
    public string? LastLaunchedAppId { get; private set; }
    public bool AmbilightPower { get; set; } = true;
    public string AmbilightStyle { get; set; } = "FOLLOW_VIDEO";
    public string AmbilightSetting { get; set; } = "NATURAL";
    public bool SawDigestAuthorization { get; private set; }

    public bool RequireDigest { get; set; } = true;
    public string ExpectedPin { get; set; } = "1234";
    public string SimAuthKey { get; } = "sim-auth-key";
    public long SimTimestamp { get; } = 1_700_000_000;

    public sealed record SimChannel(int Ccid, int Preset, string Name);
    public sealed record SimApp(string Id, string Label);

    public IReadOnlyList<SimChannel> Channels { get; } = new List<SimChannel>
    {
        new(101, 1, "Nordlys"),
        new(102, 2, "Kanal Vest"),
        new(103, 3, "Filmkanalen"),
        new(104, 4, "Sport Live"),
        new(105, 5, "Børnekanalen"),
    };

    public IReadOnlyList<SimApp> Applications { get; } = new List<SimApp>
    {
        new("app-stream", "Streamingtjeneste"),
        new("app-musik", "Musik"),
        new("app-foto", "Fotoalbum"),
    };

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var route = path.StartsWith("/6/", StringComparison.Ordinal) ? path[3..] : path;
        var isSecure = request.RequestUri.Scheme == "https";
        var body = request.Content is null
            ? null
            : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken)) as JsonObject;

        // Digest-challenge på sikre kald (undtagen pair/request, der er uautoriseret).
        if (isSecure && RequireDigest && route != "pair/request")
        {
            if (request.Headers.TryGetValues("Authorization", out var values) &&
                values.Any(v => v.StartsWith("Digest", StringComparison.OrdinalIgnoreCase)))
            {
                SawDigestAuthorization = true;
            }
            else
            {
                var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                challenge.Headers.TryAddWithoutValidation("WWW-Authenticate",
                    "Digest realm=\"JointSpace\", nonce=\"simnonce123\", qop=auth, algorithm=MD5");
                return challenge;
            }
        }

        return route switch
        {
            "system" => Json(new JsonObject
            {
                ["name"] = "Simuleret Philips TV",
                ["model"] = "65OLED865/12 (simulator)",
                ["serialnumber"] = "SIM12345",
                ["softwareversion"] = "6.4.0-sim"
            }),
            "input/key" => HandleKey(body),
            "audio/volume" => request.Method == HttpMethod.Get ? Json(VolumeJson()) : HandleVolumePost(body),
            "activities/tv" => request.Method == HttpMethod.Get ? Json(CurrentChannelJson()) : HandleTune(body),
            "channeldb/tv/channelLists/all" => Json(ChannelsJson()),
            "applications" => Json(ApplicationsJson()),
            "activities/launch" => HandleLaunch(body),
            "ambilight/supportedstyles" => Json(StylesJson()),
            "ambilight/currentconfiguration" => request.Method == HttpMethod.Get
                ? Json(new JsonObject { ["styleName"] = AmbilightStyle, ["isExpert"] = false, ["menuSetting"] = AmbilightSetting })
                : HandleAmbilightConfig(body),
            "ambilight/power" => HandleAmbilightPower(body),
            "pair/request" => Json(new JsonObject
            {
                ["auth_key"] = SimAuthKey, ["timestamp"] = SimTimestamp, ["timeout"] = 60
            }),
            "pair/grant" => HandlePairGrant(body),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent($"{{ \"error\": \"ukendt rute {route}\" }}", Encoding.UTF8, "application/json")
            }
        };
    }

    private HttpResponseMessage HandleKey(JsonObject? body)
    {
        var key = body?["key"]?.GetValue<string>() ?? "";
        LastKey = key;
        switch (key)
        {
            case "Standby": IsOn = !IsOn; break;
            case "VolumeUp": Volume = Math.Min(100, Volume + 5); Muted = false; break;
            case "VolumeDown": Volume = Math.Max(0, Volume - 5); Muted = false; break;
            case "Mute": Muted = !Muted; break;
            case "ChannelStepUp": StepChannel(+1); break;
            case "ChannelStepDown": StepChannel(-1); break;
        }
        return Json(new JsonObject());
    }

    private void StepChannel(int delta)
    {
        var idx = Channels.ToList().FindIndex(c => c.Ccid == CurrentChannelCcid);
        if (idx < 0) idx = 0;
        var next = (idx + delta + Channels.Count) % Channels.Count;
        CurrentChannelCcid = Channels[next].Ccid;
    }

    private JsonObject VolumeJson() => new()
    {
        ["current"] = Volume, ["muted"] = Muted, ["min"] = 0, ["max"] = 100
    };

    private HttpResponseMessage HandleVolumePost(JsonObject? body)
    {
        if (body?["current"] is JsonValue v && v.TryGetValue<int>(out var current))
            Volume = Math.Clamp(current, 0, 100);
        if (body?["muted"] is JsonValue m && m.TryGetValue<bool>(out var muted))
            Muted = muted;
        return Json(new JsonObject());
    }

    private JsonObject CurrentChannelJson()
    {
        var ch = Channels.First(c => c.Ccid == CurrentChannelCcid);
        return new JsonObject
        {
            ["channel"] = new JsonObject { ["ccid"] = ch.Ccid, ["preset"] = ch.Preset.ToString(), ["name"] = ch.Name },
            ["channelList"] = new JsonObject { ["id"] = "all" }
        };
    }

    private HttpResponseMessage HandleTune(JsonObject? body)
    {
        var ccid = (body?["channel"] as JsonObject)?["ccid"]?.GetValue<int>();
        if (ccid is not null && Channels.Any(c => c.Ccid == ccid))
            CurrentChannelCcid = ccid.Value;
        return Json(new JsonObject());
    }

    private JsonObject ChannelsJson()
    {
        // Samme form som det rigtige TV: top-level "Channel"-liste og
        // preset som tekst.
        var arr = new JsonArray();
        foreach (var c in Channels)
            arr.Add(new JsonObject { ["ccid"] = c.Ccid, ["preset"] = c.Preset.ToString(), ["name"] = c.Name });
        return new JsonObject { ["id"] = "all", ["Channel"] = arr };
    }

    private JsonObject ApplicationsJson()
    {
        var arr = new JsonArray();
        foreach (var a in Applications)
            arr.Add(new JsonObject
            {
                ["id"] = a.Id,
                ["label"] = a.Label,
                ["intent"] = new JsonObject
                {
                    ["action"] = "sim.launch",
                    ["extras"] = new JsonObject { ["app"] = a.Id }
                }
            });
        return new JsonObject { ["applications"] = arr };
    }

    private HttpResponseMessage HandleLaunch(JsonObject? body)
    {
        var intent = body?["intent"] as JsonObject;
        LastLaunchUri = (intent?["extras"] as JsonObject)?["uri"]?.GetValue<string>();
        LastLaunchedAppId = (intent?["extras"] as JsonObject)?["app"]?.GetValue<string>();
        return Json(new JsonObject());
    }

    private JsonObject StylesJson() => new()
    {
        ["supportedStyles"] = new JsonArray(
            new JsonObject
            {
                ["styleName"] = "FOLLOW_VIDEO",
                ["algorithms"] = new JsonArray("NATURAL", "GAME", "VIVID")
            },
            new JsonObject
            {
                ["styleName"] = "FOLLOW_AUDIO",
                ["algorithms"] = new JsonArray("ENERGY_ADAPTIVE_BRIGHTNESS", "PARTY")
            },
            new JsonObject
            {
                ["styleName"] = "Lounge light",
                ["algorithms"] = new JsonArray("HOT_LAVA", "DEEP_WATER")
            })
    };

    private HttpResponseMessage HandleAmbilightConfig(JsonObject? body)
    {
        if (body?["styleName"]?.GetValue<string>() is { } style) AmbilightStyle = style;
        if (body?["menuSetting"]?.GetValue<string>() is { } setting) AmbilightSetting = setting;
        return Json(new JsonObject());
    }

    private HttpResponseMessage HandleAmbilightPower(JsonObject? body)
    {
        AmbilightPower = body?["power"]?.GetValue<string>() == "On";
        return Json(new JsonObject());
    }

    private HttpResponseMessage HandlePairGrant(JsonObject? body)
    {
        var pin = (body?["auth"] as JsonObject)?["pin"]?.GetValue<string>();
        return pin == ExpectedPin
            ? Json(new JsonObject { ["error_id"] = "SUCCESS" })
            : Json(new JsonObject { ["error_id"] = "INVALID_PIN", ["error_text"] = "Forkert PIN (simulator)" });
    }

    private static HttpResponseMessage Json(JsonObject obj) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(obj.ToJsonString(), Encoding.UTF8, "application/json")
    };
}
