using PhilipsRemote.Core.Config;
using PhilipsRemote.Core.JointSpace;

namespace PhilipsRemote.Simulator;

/// <summary>
/// Samlet simulator: en JointSpaceClient forbundet til det simulerede TV.
/// Værtsadressen er en generisk RFC1918-testadresse — ikke en reel enhed.
/// </summary>
public sealed class SimulatedTv
{
    public const string TestHost = "192.168.1.50";

    public SimulatedTvHandler Handler { get; }
    public TvConfig Config { get; }
    public JointSpaceClient Client { get; }

    public SimulatedTv()
    {
        Handler = new SimulatedTvHandler();
        Config = new TvConfig(TestHost, "00:11:22:33:44:55", "simbruger", Handler.SimAuthKey);
        Client = new JointSpaceClient(Config, Handler, minRequestInterval: TimeSpan.Zero);
    }

    /// <summary>Opret en klient med andre credentials mod samme simulerede TV (til parringstest).</summary>
    public JointSpaceClient CreateClient(TvConfig config) =>
        new(config, Handler, minRequestInterval: TimeSpan.Zero);
}
