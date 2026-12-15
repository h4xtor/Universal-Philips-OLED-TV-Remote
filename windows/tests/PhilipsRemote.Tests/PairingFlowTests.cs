using System.Net;
using System.Text;
using PhilipsRemote.Core.Config;
using PhilipsRemote.Core.JointSpace;
using PhilipsRemote.Simulator;

namespace PhilipsRemote.Tests;

/// <summary>
/// 401-/parringshåndtering: TV'et svarer med en hel HTML-fejlside ved 401
/// (set på fysisk TV 13.12.2026). UI'et må aldrig vise den råt — i stedet
/// en venlig dansk parringsbesked via TvNotPairedException.
/// </summary>
public class PairingFlowTests
{
    private const string Html401 =
        "<html>\n<head><title>Status page</title></head>\n" +
        "<body style=\"font-family: sans-serif;\">\n" +
        "<p style=\"font-size: 1.2em;font-weight: bold;margin: 1em 0px;\">Unauthorized</p>\n" +
        "<p>The request requires user authentication</p>\n</body>\n</html>";

    /// <summary>Fake TV, der altid svarer 401 med HTML-body (som det rigtige TV).</summary>
    private sealed class Always401Handler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(Html401, Encoding.UTF8, "text/html")
            };
            response.Headers.TryAddWithoutValidation("WWW-Authenticate",
                "Digest realm=\"JointSpace\", nonce=\"testnonce\", qop=auth, algorithm=MD5");
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task UdenCredentials_GiverParringsbesked_IkkeHtml()
    {
        var handler = new Always401Handler();
        var config = new TvConfig(SimulatedTv.TestHost, null, null, null);
        using var client = new JointSpaceClient(config, handler);

        var ex = await Assert.ThrowsAsync<TvNotPairedException>(() => client.GetVolumeAsync());

        Assert.False(ex.CredentialsRejected);
        Assert.Contains("PAR TV", ex.Message);
        Assert.Contains("PIN", ex.Message);
        Assert.DoesNotContain("<html", ex.Message);
        // Ingen grund til at spørge TV'et: kaldet stoppes før afsendelse.
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task AfvisteCredentials_GiverParringsbesked_IkkeHtml()
    {
        var handler = new Always401Handler();
        var config = new TvConfig(SimulatedTv.TestHost, null, "gammel-bruger", "gammel-nøgle");
        using var client = new JointSpaceClient(config, handler);

        var ex = await Assert.ThrowsAsync<TvNotPairedException>(() => client.GetVolumeAsync());

        Assert.True(ex.CredentialsRejected);
        Assert.Contains("PAR TV", ex.Message);
        Assert.DoesNotContain("<html", ex.Message);
        Assert.DoesNotContain("Unauthorized</p>", ex.Message);
        // Første kald + digest-retry, derefter gives der op med venlig besked.
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public void SanitizeErrorBody_FjernerHtmlOgKlipper()
    {
        var sanitized = JointSpaceClient.SanitizeErrorBody(Html401);
        Assert.DoesNotContain("<", sanitized);
        Assert.Contains("Unauthorized", sanitized);

        var longBody = "<p>" + new string('x', 500) + "</p>";
        Assert.True(JointSpaceClient.SanitizeErrorBody(longBody).Length <= 181);
        Assert.Equal("", JointSpaceClient.SanitizeErrorBody(null));
        Assert.Equal("", JointSpaceClient.SanitizeErrorBody("   "));
    }

    [Fact]
    public async Task Parringsflow_RequestGrantStatus_CredentialsGemmesOgGenbruges()
    {
        var tv = new SimulatedTv();
        var anon = new TvConfig(SimulatedTv.TestHost, null, null, null);
        using var anonClient = tv.CreateClient(anon);
        var pairing = new Pairing(anonClient, tv.CreateClient);

        // Før parring: autentificeret kald giver parringsbesked.
        await Assert.ThrowsAsync<TvNotPairedException>(() => anonClient.GetVolumeAsync());

        var session = await pairing.BeginAsync();
        var granted = await pairing.GrantAsync(session, tv.Handler.ExpectedPin);
        Assert.True(granted.HasCredentials);

        // Credentials gemmes lokalt og kan genindlæses.
        var dir = Path.Combine(Path.GetTempPath(), $"philips-pairing-{Guid.NewGuid():N}");
        try
        {
            granted.Save(dir);
            var savedJson = await File.ReadAllTextAsync(Path.Combine(dir, "appsettings.local.json"));
            Assert.Contains(granted.Username!, savedJson);
            Assert.Contains(granted.AuthKey!, savedJson);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }

        // Efter parring virker status med det samme (ingen genstart nødvendig).
        using var pairedClient = tv.CreateClient(granted);
        var volume = await pairedClient.GetVolumeAsync();
        Assert.Equal(tv.Handler.Volume, volume.Current);
        var channel = await pairedClient.GetCurrentChannelAsync();
        Assert.NotNull(channel);
    }
}
