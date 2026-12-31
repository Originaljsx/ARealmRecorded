using Dalamud.Configuration;

namespace ARealmRecorded;

public class Configuration : PluginConfiguration, IPluginConfiguration
{
    public int Version { get; set; }
    public string LastLoadedReplay;
    public bool EnableRecordingIcon = false;
    public int MaxAutoRenamedReplays = 30;
    public int MaxDeletedReplays = 10;
    public bool EnablePlaybackControlHiding = false;
    public bool EnableHideOwnName = false;
    public bool EnableQuickLoad = true;
    public bool EnableJumpToTime = false;
    public float MaxSeekDelta = 100;
    public float CustomSpeedPreset = 30;
    public bool EnableWaymarks = true;
    public bool EnableRealNames = true;
    public bool EnableHotbars = true;
    public bool EnableTargetAbilities = true;
    public bool EnableRecentAbilities = true;
    public int TargetAbilitiesX = -1; // -1 until it has been moved
    public int TargetAbilitiesY = -1;
    public int RecentAbilitiesX = -1; // The right side, new abilities are added there
    public int RecentAbilitiesY = -1;
    public int PlaybackWindowX = -1; // -1 until it has been moved
    public int PlaybackWindowY = -1;
}