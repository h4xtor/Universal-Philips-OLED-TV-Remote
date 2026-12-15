using PhilipsRemote.Core.Network;

namespace PhilipsRemote.Tests;

/// <summary>
/// Tests for automatisk TV-søgning (SSDP). Parsing, match og request-format
/// er rene funktioner og testes direkte. Netværksdelen (UDP send/modtag)
/// kan IKKE testes på denne VM: UDP-afsendelse er blokeret på OS-niveau
/// ("Permission denied", verificeret med et minimalt testprogram) — og et
/// rigtigt TV svarer ikke her. Multicast-svaret fra et fysisk TV kræver
/// derfor stadig fysisk TV-verifikation.
/// </summary>
public class DiscoveryTests
{
    private const string PhilipsResponse =
        "HTTP/1.1 200 OK\r\n" +
        "CACHE-CONTROL: max-age=1800\r\n" +
        "LOCATION: http://192.168.1.50:1925/dmr.xml\r\n" +
        "SERVER: Linux/2.6.35 UPnP/1.0 PhilipsIntelSDK/1.4\r\n" +
        "ST: urn:schemas-upnp-org:device:MediaRenderer:1\r\n" +
        "USN: uuid:12345678-1234-1234-1234-123456789012::urn:schemas-upnp-org:device:MediaRenderer:1\r\n" +
        "\r\n";

    [Fact]
    public void BuildSearchRequest_IndeholderMSearchOgMulticastHost()
    {
        var request = TvDiscovery.BuildSearchRequest("urn:schemas-upnp-org:device:MediaRenderer:1");
        Assert.StartsWith("M-SEARCH * HTTP/1.1", request);
        Assert.Contains("HOST: 239.255.255.250:1900", request);
        Assert.Contains("MAN: \"ssdp:discover\"", request);
        Assert.Contains("ST: urn:schemas-upnp-org:device:MediaRenderer:1", request);
    }

    [Fact]
    public void ParseResponse_PhilipsTv_ReturnererHostOgLocation()
    {
        var tv = TvDiscovery.ParseResponse(PhilipsResponse);
        Assert.NotNull(tv);
        Assert.Equal("192.168.1.50", tv!.Host);
        Assert.Equal("http://192.168.1.50:1925/dmr.xml", tv.Location);
        Assert.Contains("Philips", tv.Server);
    }

    [Fact]
    public void ParseResponse_IkkePhilips_ReturnererNull()
    {
        var other = PhilipsResponse.Replace("PhilipsIntelSDK/1.4", "GenericSDK/1.0");
        Assert.Null(TvDiscovery.ParseResponse(other));
    }

    [Fact]
    public void ParseResponse_ManglendeLocation_ReturnererNull()
    {
        var noLocation = PhilipsResponse.Replace("LOCATION: http://192.168.1.50:1925/dmr.xml\r\n", "");
        Assert.Null(TvDiscovery.ParseResponse(noLocation));
    }

    [Fact]
    public void ParseResponse_OffentligAdresse_ReturnererNull()
    {
        var publicIp = PhilipsResponse.Replace("192.168.1.50", "8.8.8.8");
        Assert.Null(TvDiscovery.ParseResponse(publicIp));
    }

    [Fact]
    public void ParseResponse_SmaaBogstaverIHeaders_ParsesAlligevel()
    {
        var lower = PhilipsResponse
            .Replace("LOCATION:", "location:")
            .Replace("SERVER:", "server:");
        var tv = TvDiscovery.ParseResponse(lower);
        Assert.NotNull(tv);
        Assert.Equal("192.168.1.50", tv!.Host);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ikke et SSDP-svar")]
    [InlineData("HTTP/1.1 200 OK\r\nLOCATION: http://192.168.1.50:1925/dmr.xml\r\n\r\n")]
    public void ParseResponse_UgyldigtSvar_ReturnererNull(string response) =>
        Assert.Null(TvDiscovery.ParseResponse(response));
}


/// <summary>
/// Tests for den hærdede LAN-opdagelse: bredere SSDP-match, subnet-
/// beregning og Philips-identifikation via JointSpace /system-fixtures.
/// Selve netværksdelen (multicast/subnet-scan mod et rigtigt TV) kan ikke
/// testes på denne VM og kræver fysisk TV-verifikation.
/// </summary>
public class DiscoveryHardeningTests
{
    private const string Base =
        "HTTP/1.1 200 OK\r\n" +
        "LOCATION: http://192.168.1.50:1925/dmr.xml\r\n" +
        "ST: urn:schemas-upnp-org:device:MediaRenderer:1\r\n" +
        "USN: uuid:12345678-1234-1234-1234-123456789012::urn:schemas-upnp-org:device:MediaRenderer:1\r\n" +
        "\r\n";

    [Fact]
    public void SearchTargets_IndeholderAlleSoegemaal()
    {
        Assert.Contains("ssdp:all", TvDiscovery.SearchTargets);
        Assert.Contains("upnp:rootdevice", TvDiscovery.SearchTargets);
        Assert.Contains("urn:schemas-upnp-org:device:MediaRenderer:1", TvDiscovery.SearchTargets);
        Assert.Contains("urn:dial-multiscreen-org:device:dial:1", TvDiscovery.SearchTargets);
    }

    [Fact]
    public void ParseCandidate_UdenPhilipsNaevnelse_ErKandidatTilVerifikation()
    {
        var candidate = TvDiscovery.ParseCandidate(
            Base.Replace("dmr.xml", "description.xml") +
            "");
        Assert.NotNull(candidate);
        Assert.False(candidate!.MentionsPhilips);
        Assert.Equal("192.168.1.50", candidate.Tv.Host);
        // ParseResponse kræver stadig Philips-nævnelse.
        Assert.Null(TvDiscovery.ParseResponse(Base));
    }

    [Fact]
    public void ParseResponse_PhilipsIUsn_Matcher()
    {
        var response = Base.Replace(
            "uuid:12345678-1234-1234-1234-123456789012",
            "uuid:philips-tv-1234");
        Assert.NotNull(TvDiscovery.ParseResponse(response));
    }

    [Fact]
    public void ParseCandidate_OffentligAdresse_Afvises()
    {
        Assert.Null(TvDiscovery.ParseCandidate(Base.Replace("192.168.1.50", "8.8.8.8")));
    }

    [Theory]
    [InlineData("192.168.1.10", "255.255.255.0", 253)]   // /24 minus egen adresse
    [InlineData("10.0.0.5", "255.0.0.0", 253)]          // bredt net begrænses til /24
    [InlineData("172.16.3.7", "255.255.255.128", 125)]  // /25 minus egen adresse
    public void SubnetHosts_BeregnerVaerter(string ip, string mask, int expected)
    {
        var hosts = TvDiscovery.SubnetHosts(
            System.Net.IPAddress.Parse(ip), System.Net.IPAddress.Parse(mask));
        Assert.Equal(expected, hosts.Count);
        Assert.DoesNotContain(System.Net.IPAddress.Parse(ip), hosts);
    }

    [Fact]
    public void IdentifySystemJson_PhilipsSvar_Genkendes()
    {
        var json = """{"name":"65OLED865/12","model":"65OLED865/12","serialnumber":"ABC123","softwareversion":"TPM191E_R.101.002.178.000"}""";
        var (isPhilips, name, model) = TvDiscovery.IdentifySystemJson(json);
        Assert.True(isPhilips);
        Assert.Equal("65OLED865/12", name);
        Assert.Equal("65OLED865/12", model);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ikke json")]
    [InlineData("""{"name":"Router"}""")]                 // ingen Philips-felter
    [InlineData("""{"softwareversion":"1.0"}""")]          // ingen identitet
    [InlineData("""[1,2,3]""")]
    public void IdentifySystemJson_IkkePhilips_Afvises(string json) =>
        Assert.False(TvDiscovery.IdentifySystemJson(json).IsPhilips);

    [Fact]
    public async Task ProbeSystemAsync_MedFalskHandler_FinderPhilips()
    {
        var handler = new FakeSystemHandler(
            """{"name":"Philips TV","model":"65OLED865/12","softwareversion":"TPM191E"}""");
        var probe = await TvDiscovery.ProbeSystemAsync("192.168.1.50", handler);
        Assert.True(probe.IsPhilips);
        Assert.Equal("65OLED865/12", probe.Model);
    }

    [Fact]
    public async Task ProbeSystemAsync_OffentligAdresse_ProevesIkke()
    {
        var handler = new FakeSystemHandler("""{"name":"Philips TV","model":"X","softwareversion":"1"}""");
        var probe = await TvDiscovery.ProbeSystemAsync("8.8.8.8", handler);
        Assert.False(probe.IsPhilips);
        Assert.Equal(0, handler.Calls);
    }

    private sealed class FakeSystemHandler : HttpMessageHandler
    {
        private readonly string _json;
        public int Calls;
        public FakeSystemHandler(string json) => _json = json;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(_json),
            });
        }
    }
}
