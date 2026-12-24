using System.Xml.Serialization;

namespace Jellyfin.Plugin.StreamLimit.Configuration;

/// <summary>
/// Plugin configuration.
/// </summary>
[XmlRoot("StreamLimiterConfiguration")]
public class PluginConfiguration : MediaBrowser.Model.Plugins.BasePluginConfiguration
{
    /// <summary>
    /// Default message title, used when none is configured.
    /// </summary>
    public const string DefaultMessageTitle = "Stream Limit";

    /// <summary>
    /// Default message text, used when none is configured.
    /// </summary>
    public const string DefaultMessageText = "Active streams exceeded";

    /// <summary>
    /// Default message text of a stream blocked by <see cref="SingleNetworkPerUser"/>.
    /// </summary>
    public const string DefaultNetworkMessageText = "This account is already playing from another connection";

    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        UserStreamLimits = string.Empty;
        MessageTitle = DefaultMessageTitle;
        MessageText = DefaultMessageText;
        DefaultMaxStreams = 0;
        KillTranscodeJobs = true;
        ForceLogoutOnLimit = false;
        EnableHardBlock = true;
        BlockPlaybackInfo = true;
        BlockUnidentifiedRequests = false;
        ShowLimitPopup = false;
        NotifyNativeApps = true;
        EnableWebMessage = true;
        ExemptAdministrators = true;
        LogBlocksToActivity = true;
        WebhookUrl = string.Empty;
        WebhookOnBlock = true;
        WebhookOnAdminKick = false;
        CountPlaybacks = false;
        MaxTranscodesPerUser = 0;
        SingleNetworkPerUser = false;
        SingleNetworkExemptsOwnLimits = true;
        NetworkMessageText = DefaultNetworkMessageText;
        ConfigVersion = 0;
    }

    /// <summary>
    /// Gets or sets a value indicating whether all the simultaneous streams of a user must come
    /// from the same network (public IP address). Off by default. On, the stream limit counts
    /// within that network, and a stream from any other network is refused while one is active:
    /// for example, a limit of 3 allows 3 streams at home and none from elsewhere meanwhile.
    /// Only applies to users with a stream limit. See <see cref="Gate.ClientNetwork"/> for what
    /// counts as one network.
    /// </summary>
    [XmlElement(ElementName = "SingleNetworkPerUser")]
    public bool SingleNetworkPerUser { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether users with their own stream limit are left out of
    /// <see cref="SingleNetworkPerUser"/>. On by default: a limit set by hand is an exception.
    /// </summary>
    [XmlElement(ElementName = "SingleNetworkExemptsOwnLimits")]
    public bool SingleNetworkExemptsOwnLimits { get; set; }

    /// <summary>
    /// Gets or sets the text of the message shown when a stream is blocked by
    /// <see cref="SingleNetworkPerUser"/>.
    /// </summary>
    [XmlElement(ElementName = "NetworkMessageText")]
    public string NetworkMessageText { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the stream limit counts each playback instead of
    /// each device. Off by default (one device = one stream). On, several playbacks from one
    /// device (browser tabs, which share one device id, or clients sending a copied device id)
    /// each count, through their PlaySessionId. A playback that only overlaps briefly (a quality
    /// switch, the next episode) is never refused. Needs <see cref="EnableHardBlock"/>.
    /// </summary>
    [XmlElement(ElementName = "CountPlaybacks")]
    public bool CountPlaybacks { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of simultaneous video transcodes per user, whatever their
    /// stream limit and devices. 0 or less means unlimited. Remuxes (video copied) and audio are
    /// not counted. Over the limit, the newest transcode is stopped (its ffmpeg job killed and its
    /// requests refused), so one account cannot saturate the server's encoder. Works without
    /// <see cref="EnableHardBlock"/>; administrators are exempt with <see cref="ExemptAdministrators"/>.
    /// </summary>
    [XmlElement(ElementName = "MaxTranscodesPerUser")]
    public int MaxTranscodesPerUser { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the plugin injects a small script into
    /// the Jellyfin web client so that a blocked stream shows a single clean custom
    /// message (title + text) instead of the client's built-in "playback not allowed"
    /// dialog. Web clients only (browser, Android webview, iOS web): native apps
    /// (Swiftfin, etc.) never load the web client and are unaffected. The script tag
    /// is added to index.html on the fly as it is served (nothing is written to the
    /// web folder), and the setting is read per request: toggling it needs no restart.
    /// </summary>
    [XmlElement(ElementName = "EnableWebMessage")]
    public bool EnableWebMessage { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether administrators are exempt from every
    /// stream limit (explicit and default). On by default: an admin testing the
    /// server, or watching on several screens, should never be blocked.
    /// </summary>
    [XmlElement(ElementName = "ExemptAdministrators")]
    public bool ExemptAdministrators { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a blocked stream is recorded in the
    /// server's activity log (Dashboard > Activity), with the user, device, client
    /// and IP address. Throttled to one entry per user and device every 5 minutes.
    /// </summary>
    [XmlElement(ElementName = "LogBlocksToActivity")]
    public bool LogBlocksToActivity { get; set; }

    /// <summary>
    /// Gets or sets the webhook notified of blocked streams: a Discord webhook URL (gets a
    /// Discord embed) or any other http/https endpoint (gets a generic JSON document, also
    /// accepted by the Apprise API <c>/notify</c> endpoint). Empty disables webhooks.
    /// </summary>
    [XmlElement(ElementName = "WebhookUrl")]
    public string WebhookUrl { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the webhook is called when a stream is
    /// blocked (one call per user and device every 5 minutes).
    /// </summary>
    [XmlElement(ElementName = "WebhookOnBlock")]
    public bool WebhookOnBlock { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the webhook is called when an administrator
    /// stops a stream from the live view.
    /// </summary>
    [XmlElement(ElementName = "WebhookOnAdminKick")]
    public bool WebhookOnAdminKick { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the server message (title + text) of a block
    /// is also sent to web-based clients (jellyfin-web, the jellyfin-android and jellyfin-ios
    /// apps). Off by default: those clients already show the injected custom popup
    /// (<see cref="EnableWebMessage"/>) or their own "playback not allowed" dialog, so the
    /// server message would only add a redundant second dialog there. Native apps are covered
    /// by <see cref="NotifyNativeApps"/>.
    /// </summary>
    [XmlElement(ElementName = "ShowLimitPopup")]
    public bool ShowLimitPopup { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the server message (title + text, placeholders
    /// resolved) of a block is sent to native apps (Android TV, Swiftfin, Streamyfin, Findroid,
    /// AFinity, Kodi...), shown as a 10 second notice. On by default: native apps cannot run the
    /// injected web popup, and without a message a blocked user only sees an endless spinner.
    /// Also routes the message to the web UI of the jellyfin-android app when its native player
    /// is blocked. Throttled to one message per user and device every 30 seconds.
    /// </summary>
    [XmlElement(ElementName = "NotifyNativeApps")]
    public bool NotifyNativeApps { get; set; }

    /// <summary>
    /// Gets or sets the schema version of this configuration. 0 means "pre-1.1 or
    /// never migrated": a config loaded from an old install has no ConfigVersion
    /// element, so XmlSerializer leaves this at the constructor default (0) and the
    /// one-time migration runs. See <see cref="ConfigurationMigration"/>.
    /// </summary>
    [XmlElement(ElementName = "ConfigVersion")]
    public int ConfigVersion { get; set; }

    /// <summary>
    /// Gets or sets the JSON string containing user stream limits.
    /// Format: object mapping user IDs (GUID without dashes) to maximum allowed streams.
    /// </summary>
    [XmlElement(ElementName = "UserStreamLimits")]
    public string UserStreamLimits { get; set; }

    /// <summary>
    /// Gets or sets the title of the message shown when the stream limit is exceeded.
    /// </summary>
    [XmlElement(ElementName = "MessageTitle")]
    public string MessageTitle { get; set; }

    /// <summary>
    /// Gets or sets the text of the message shown when the stream limit is exceeded.
    /// </summary>
    [XmlElement(ElementName = "MessageText")]
    public string MessageText { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of simultaneous streams applied to users
    /// that have no explicit limit configured. 0 or less means unlimited.
    /// </summary>
    [XmlElement(ElementName = "DefaultMaxStreams")]
    public int DefaultMaxStreams { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether active transcode jobs of the offending
    /// stream are killed server side. This stops clients that ignore the remote
    /// stop command (clients without remote-control support).
    /// </summary>
    [XmlElement(ElementName = "KillTranscodeJobs")]
    public bool KillTranscodeJobs { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the offending device is logged out
    /// when the limit is exceeded. Logging out deletes the device record (its access
    /// token is revoked and the entry disappears from Settings > Devices). This is
    /// the most aggressive enforcement and also cuts direct-play HTTP streams, but
    /// it forces the user to sign in again on that device.
    /// </summary>
    [XmlElement(ElementName = "ForceLogoutOnLimit")]
    public bool ForceLogoutOnLimit { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether media requests over the limit are
    /// rejected at the HTTP level (403 before any media byte is served). This works
    /// for every client, including ones that ignore remote stop commands, because
    /// the stream never starts.
    /// </summary>
    [XmlElement(ElementName = "EnableHardBlock")]
    public bool EnableHardBlock { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether PlaybackInfo requests are answered
    /// with a "not allowed" playback error when the user is at their limit, so
    /// clients show a proper error dialog before attempting to stream.
    /// </summary>
    [XmlElement(ElementName = "BlockPlaybackInfo")]
    public bool BlockPlaybackInfo { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether media requests whose user cannot be
    /// identified (no usable token) are rejected instead of allowed. Off by default:
    /// fail-open avoids breaking exotic-but-legitimate clients; strict setups can
    /// enable it to close the anonymous-request loophole.
    /// </summary>
    [XmlElement(ElementName = "BlockUnidentifiedRequests")]
    public bool BlockUnidentifiedRequests { get; set; }

    /// <summary>
    /// Gets the message title to display, falling back to the default when empty.
    /// </summary>
    [XmlIgnore]
    public string ResolvedMessageTitle
        => string.IsNullOrWhiteSpace(MessageTitle) ? DefaultMessageTitle : MessageTitle;

    /// <summary>
    /// Gets the message text to display, falling back to the default when empty.
    /// </summary>
    [XmlIgnore]
    public string ResolvedMessageText
        => string.IsNullOrWhiteSpace(MessageText) ? DefaultMessageText : MessageText;

    /// <summary>
    /// Gets the message text to display for a block, falling back to the default when empty.
    /// </summary>
    /// <param name="otherNetwork">Whether <see cref="SingleNetworkPerUser"/> blocked the stream.</param>
    /// <returns>The message text.</returns>
    public string GetMessageText(bool otherNetwork)
    {
        if (!otherNetwork)
        {
            return ResolvedMessageText;
        }

        return string.IsNullOrWhiteSpace(NetworkMessageText) ? DefaultNetworkMessageText : NetworkMessageText;
    }
}
