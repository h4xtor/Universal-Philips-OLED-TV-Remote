namespace PhilipsRemote.Core.JointSpace;

/// <summary>JointSpace-tastekoder (POST /6/input/key). Genbrugt fra Android-appen.</summary>
public static class Keys
{
    public const string Standby = "Standby";
    public const string Home = "Home";
    public const string Back = "Back";
    public const string Source = "Source";
    public const string WatchTv = "WatchTV";
    public const string Confirm = "Confirm";
    public const string CursorUp = "CursorUp";
    public const string CursorDown = "CursorDown";
    public const string CursorLeft = "CursorLeft";
    public const string CursorRight = "CursorRight";
    public const string VolumeUp = "VolumeUp";
    public const string VolumeDown = "VolumeDown";
    public const string Mute = "Mute";
    public const string ChannelStepUp = "ChannelStepUp";
    public const string ChannelStepDown = "ChannelStepDown";
    public const string Guide = "Guide";
    public const string Info = "Info";
    public const string Options = "Options";
    public const string PlayPause = "PlayPause";
    public const string Stop = "Stop";
    public const string Record = "Record";
    public const string Rewind = "Rewind";
    public const string FastForward = "FastForward";
    public const string Previous = "Previous";
    public const string Next = "Next";
    public const string RedColour = "RedColour";
    public const string GreenColour = "GreenColour";
    public const string YellowColour = "YellowColour";
    public const string BlueColour = "BlueColour";
    public const string AmbilightOnOff = "AmbilightOnOff";

    public static string Digit(int digit) =>
        digit is >= 0 and <= 9 ? $"Digit{digit}" : throw new ArgumentOutOfRangeException(nameof(digit));
}
