using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Data.Queries;
using Jellyfin.Plugin.StreamLimit.Configuration;
using Jellyfin.Plugin.StreamLimit.Notifications;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamLimit.Gate;

/// <summary>
/// Global MVC resource filter that rejects media requests over the user's stream
/// limit at the HTTP level, before any media byte is served.
/// </summary>
/// <remarks>
/// This is the enforcement layer that works for every client, including ones that
/// ignore remote stop commands (Infuse, external players, Streamyfin in background): a stream that
/// is never served cannot be played. The filter fails open — requests whose user
/// cannot be identified are never blocked.
/// </remarks>
public sealed class StreamGateFilter : IAsyncResourceFilter
{
    private readonly StreamSlotTracker _tracker;
    private readonly EnforcedDeviceRegistry _enforcedDevices;
    private readonly CastReceiverRegistry _castReceivers;
    private readonly BlockActivityLogger _activityLogger;
    private readonly WebhookNotifier _webhookNotifier;
    private readonly BlockMessenger _messenger;
    private readonly IUserManager _userManager;
    private readonly StreamLimitManager _limitManager;
    private readonly ISessionManager _sessionManager;
    private readonly IAuthorizationContext _authorizationContext;
    private readonly IDeviceManager _deviceManager;
    private readonly ILibraryManager _libraryManager;
    private readonly PlaybackTracker _playbacks;
    private readonly PlaybackLimitEnforcer _playbackEnforcer;
    private readonly ILogger<StreamGateFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamGateFilter"/> class.
    /// </summary>
    /// <param name="tracker">The slot tracker.</param>
    /// <param name="enforcedDevices">The devices the reactive limiter just stopped.</param>
    /// <param name="castReceivers">The cast receivers playing with another device's token.</param>
    /// <param name="activityLogger">The activity log writer for blocked streams.</param>
    /// <param name="webhookNotifier">The webhook notifier.</param>
    /// <param name="messenger">The blocked-message sender.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="limitManager">The stream limit manager.</param>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="authorizationContext">Instance of the <see cref="IAuthorizationContext"/> interface.</param>
    /// <param name="deviceManager">Instance of the <see cref="IDeviceManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="playbacks">The per-playback tracker.</param>
    /// <param name="playbackEnforcer">The per-playback rules (count playbacks, transcode limit).</param>
    /// <param name="logger">The logger.</param>
    public StreamGateFilter(
        StreamSlotTracker tracker,
        EnforcedDeviceRegistry enforcedDevices,
        CastReceiverRegistry castReceivers,
        BlockActivityLogger activityLogger,
        WebhookNotifier webhookNotifier,
        BlockMessenger messenger,
        IUserManager userManager,
        StreamLimitManager limitManager,
        ISessionManager sessionManager,
        IAuthorizationContext authorizationContext,
        IDeviceManager deviceManager,
        ILibraryManager libraryManager,
        PlaybackTracker playbacks,
        PlaybackLimitEnforcer playbackEnforcer,
        ILogger<StreamGateFilter> logger)
    {
        _tracker = tracker;
        _enforcedDevices = enforcedDevices;
        _castReceivers = castReceivers;
        _activityLogger = activityLogger;
        _webhookNotifier = webhookNotifier;
        _messenger = messenger;
        _userManager = userManager;
        _limitManager = limitManager;
        _sessionManager = sessionManager;
        _authorizationContext = authorizationContext;
        _deviceManager = deviceManager;
        _libraryManager = libraryManager;
        _playbacks = playbacks;
        _playbackEnforcer = playbackEnforcer;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var configuration = Plugin.Instance?.Configuration;
        var descriptor = context.ActionDescriptor as ControllerActionDescriptor;
        var kind = StreamGateEndpoints.Classify(descriptor?.ControllerName, descriptor?.ActionName);

        // The hard block gates every limited user; the transcode limit works on its own too.
        var hardBlock = configuration?.EnableHardBlock == true;
        var transcodeRule = configuration?.MaxTranscodesPerUser > 0;
        if (kind == GateKind.None
            || configuration is null
            || (!hardBlock && !transcodeRule))
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Theme songs and video backdrops play through the same endpoints while the
        // user merely browses the library; they must never hold a playback slot.
        if (kind == GateKind.MediaBytes && IsThemeMedia(context))
        {
            await next().ConfigureAwait(false);
            return;
        }

        Guid userId;
        string deviceId;
        try
        {
            var identity = await ResolveIdentityAsync(context.HttpContext).ConfigureAwait(false);
            if (identity is null)
            {
                // Fail open by default: an unidentifiable request is Jellyfin's to
                // police, not ours. Strict setups can opt into fail-closed.
                if (kind == GateKind.MediaBytes && hardBlock && configuration.BlockUnidentifiedRequests)
                {
                    _logger.LogInformation("Stream gate denied unidentified media request on {Path}", context.HttpContext.Request.Path);
                    var unidentified = RenderMessage(MessageValues.Empty);
                    TagBlockedResponse(context.HttpContext, unidentified);
                    context.Result = Forbidden(unidentified.Text);
                    return;
                }

                await next().ConfigureAwait(false);
                return;
            }

            (userId, deviceId) = identity.Value;
            if (kind == GateKind.StartupCheck)
            {
                RememberCastReceiver(context, userId, deviceId);
            }
            else
            {
                deviceId = ResolveCastReceiver(context, userId, deviceId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stream gate could not resolve the request identity; letting the request through");
            await next().ConfigureAwait(false);
            return;
        }

        if (kind == GateKind.StartupCheck && (!hardBlock || !configuration.BlockPlaybackInfo))
        {
            await next().ConfigureAwait(false);
            return;
        }

        // limit: the device limit (hard block). The per-playback rules run on top of it.
        var limit = hardBlock ? _limitManager.GetEffectiveLimit(userId) : 0;
        var playbackLimit = limit > 0 ? _playbackEnforcer.GetPlaybackLimit(configuration, userId) : 0;
        var transcodeLimit = kind == GateKind.MediaBytes ? _playbackEnforcer.GetTranscodeLimit(configuration, userId) : 0;
        if (limit <= 0 && transcodeLimit <= 0)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var playingDeviceIds = limit > 0 ? GetPlayingDeviceIds(userId) : Array.Empty<string>();
        var network = limit > 0 ? GetNetworkCheck(context.HttpContext, userId) : NetworkCheck.None;

        if (kind == GateKind.StartupCheck)
        {
            var startup = _tracker.Check(userId, deviceId, limit, playingDeviceIds, network);
            if (startup == SlotDecision.Allowed)
            {
                await next().ConfigureAwait(false);
                return;
            }

            _logger.LogInformation(
                "Stream gate denied playback negotiation. User: {UserId}, device: {DeviceId}, limit: {Limit}, reason: {Reason}",
                userId,
                deviceId,
                limit,
                startup);
            var negotiationBlock = ReportBlocked(context.HttpContext, userId, deviceId, limit, playingDeviceIds, startup);
            context.Result = CreateStartupDenialResult(descriptor!.ActionName, negotiationBlock.Text);
            return;
        }

        var decision = limit > 0
            ? _tracker.Enter(userId, deviceId, limit, playingDeviceIds, network)
            : SlotDecision.Allowed;
        if (decision != SlotDecision.Allowed)
        {
            if (decision == SlotDecision.MovedToOtherNetwork)
            {
                // Its session is still reported as playing, now from the other network: it must
                // not count, or it would keep the user's other devices from starting a stream.
                _enforcedDevices.Record(userId, deviceId);
            }

            _logger.LogInformation(
                "Stream gate denied media request. User: {UserId}, device: {DeviceId}, limit: {Limit}, reason: {Reason}, action: {Action}",
                userId,
                deviceId,
                limit,
                decision,
                descriptor!.ActionName);
            var mediaBlock = ReportBlocked(context.HttpContext, userId, deviceId, limit, playingDeviceIds, decision);
            context.Result = Forbidden(mediaBlock.Text);
            return;
        }

        // Per playback: every gated playback is tracked (the live view shows several playbacks
        // of one device, such as browser tabs); the two opt-in rules (count each playback, video
        // transcode limit) are applied on top. Checked before the response is registered, so a
        // refusal answers this request with a 403 instead of aborting it.
        var playSessionId = GetPlaySessionId(context.HttpContext);
        var itemId = GetItemId(context);
        var tracked = false;
        {
            var isVideo = StreamGateEndpoints.CanTranscodeVideo(descriptor!.ActionName, context.HttpContext.Request.Query["static"].FirstOrDefault());
            var observation = _playbacks.Observe(userId, deviceId, playSessionId, itemId, isVideo);
            if (observation is not null)
            {
                tracked = true;
                var refused = observation.DeniedReason;
                if (refused is null)
                {
                    _playbackEnforcer.Check(userId);
                    refused = _playbacks.GetDenial(userId, deviceId, playSessionId, itemId);
                }

                if (refused is not null)
                {
                    _logger.LogDebug(
                        "Stream gate refused a request of playback {PlaySessionId} (user {UserId}, device {DeviceId}): {Reason}",
                        playSessionId,
                        userId,
                        deviceId,
                        refused);
                    // TryEnter claimed (or refreshed) the device slot for this request: a refused
                    // playback must not keep the device counting, unless another playback of
                    // the device is really streaming.
                    if (limit > 0 && !_playbacks.HasOtherLivePlayback(userId, deviceId, playSessionId, itemId))
                    {
                        _tracker.ReleaseDevice(userId, deviceId);
                    }

                    var playbackBlock = RenderMessage(MessageValues.Empty);
                    TagBlockedResponse(context.HttpContext, playbackBlock);
                    context.Result = Forbidden(playbackBlock.Text);
                    return;
                }

                if (observation.IsNew && (playbackLimit > 0 || transcodeLimit > 0))
                {
                    // Direct-play and progressive streams make no further request to refuse:
                    // check again once the overlap grace is over.
                    _playbackEnforcer.ScheduleCheck(userId);
                }
            }
        }

        // Admitted: if the reactive limiter stopped this device earlier, it is now a
        // legitimate stream again and its session must count normally.
        if (limit > 0)
        {
            _enforcedDevices.ClearOnReentry(userId, deviceId);
        }

        // Hold the slot while the response really streams: a direct-play download is a
        // single request that can last hours and keeps counting as long as it writes bytes.
        // An open response that writes nothing (half-open connection, paused player, a
        // Jellyfin segment wait that ignores the client's disconnect) stops counting after
        // StreamSlotTracker.ActiveResponseWindow. The abort handle lets an admin kick (and
        // the idle abort) cut this response; once the request is aborted or completed the
        // registration never counts again.
        var httpContext = context.HttpContext;
        // Without a device limit (only the transcode limit applies) the response holds no slot.
        var holdsSlot = limit > 0;
        var registration = holdsSlot
            ? _tracker.BeginRequest(userId, deviceId, httpContext.Abort, httpContext.RequestAborted, network.Current)
            : _tracker.CreateDetachedRequest(httpContext.Abort, httpContext.RequestAborted);
        if (tracked)
        {
            _playbacks.Attach(userId, deviceId, playSessionId, itemId, registration);
        }

        IHttpResponseBodyFeature? originalBody = null;
        try
        {
            // Ends the registration even if this filter's continuation never runs.
            httpContext.Response.OnCompleted(
                static state =>
                {
                    var (tracker, user, device, request, slot) = ((StreamSlotTracker, Guid, string, StreamSlotTracker.MediaRequest, bool))state;
                    EndRegistration(tracker, user, device, request, slot);
                    return Task.CompletedTask;
                },
                (_tracker, userId, deviceId, registration, holdsSlot));

            originalBody = WrapResponseBody(httpContext, registration);
            await next().ConfigureAwait(false);
        }
        finally
        {
            if (originalBody is not null)
            {
                httpContext.Features.Set(originalBody);
            }

            EndRegistration(_tracker, userId, deviceId, registration, holdsSlot);
        }
    }

    private static void EndRegistration(StreamSlotTracker tracker, Guid userId, string deviceId, StreamSlotTracker.MediaRequest registration, bool holdsSlot)
    {
        if (holdsSlot)
        {
            tracker.EndRequest(userId, deviceId, registration);
        }
        else
        {
            StreamSlotTracker.EndDetachedRequest(registration);
        }
    }

    private static string? GetPlaySessionId(HttpContext httpContext)
    {
        // Query keys are case-insensitive: covers PlaySessionId and playSessionId.
        var value = httpContext.Request.Query["PlaySessionId"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? GetItemId(ResourceExecutingContext context)
        => context.RouteData.Values.TryGetValue("itemId", out var raw) ? raw?.ToString() : null;

    // Routes the response body through an ActivityStream so the tracker sees when bytes are
    // actually written. StreamResponseBodyFeature passes StartAsync/CompleteAsync through the
    // stream and serves SendFileAsync (PhysicalFileResult) by copying through it, exactly like
    // ASP.NET's own response-compression wrapper. Fails open: on any problem the response is
    // left untouched (it still counts by its start and end).
    private IHttpResponseBodyFeature? WrapResponseBody(HttpContext httpContext, StreamSlotTracker.MediaRequest registration)
    {
        try
        {
            var original = httpContext.Features.Get<IHttpResponseBodyFeature>();
            if (original is null)
            {
                return null;
            }

            var tracker = _tracker;
            var activity = new ActivityStream(original.Stream, () => tracker.Touch(registration));
            httpContext.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(activity, original));
            return original;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stream gate could not observe the response body");
            return null;
        }
    }

    /// <summary>
    /// The response headers carrying a block's resolved message: percent-encoded UTF-8
    /// (<c>decodeURIComponent</c> in the web script), since header values must be ASCII.
    /// </summary>
    public const string TitleHeader = "X-StreamLimit-Title";

    /// <summary>
    /// See <see cref="TitleHeader"/>.
    /// </summary>
    public const string MessageHeader = "X-StreamLimit-Message";

    private static void TagBlockedResponse(HttpContext httpContext, (string Title, string Text) message)
    {
        // Lets the injected web script reliably recognize our block on any response
        // and show this block's resolved wording.
        var headers = httpContext.Response.Headers;
        headers["X-StreamLimit"] = "1";
        headers[TitleHeader] = Uri.EscapeDataString(message.Title);
        headers[MessageHeader] = Uri.EscapeDataString(message.Text);

        // Jellyfin's CORS policy exposes no headers, so a web client served from another
        // origin could not read ours. Expose them on cross-origin requests; merged at
        // response start so a value set later in the pipeline is kept.
        if (!string.IsNullOrEmpty(httpContext.Request.Headers.Origin))
        {
            httpContext.Response.OnStarting(
                static state =>
                {
                    var response = (HttpResponse)state;
                    response.Headers.AccessControlExposeHeaders = MergeExposedHeaders(response.Headers.AccessControlExposeHeaders.ToString());
                    return Task.CompletedTask;
                },
                httpContext.Response);
        }
    }

    /// <summary>
    /// Adds the plugin's headers to an <c>Access-Control-Expose-Headers</c> value.
    /// </summary>
    /// <param name="existing">The current value, may be empty.</param>
    /// <returns>The merged value.</returns>
    public static string MergeExposedHeaders(string? existing)
    {
        var names = (existing ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        foreach (var name in new[] { "X-StreamLimit", TitleHeader, MessageHeader })
        {
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }

        return string.Join(", ", names);
    }

    private static ObjectResult Forbidden(string text)
        => new(new { Message = text }) { StatusCode = StatusCodes.Status403Forbidden };

    private static IActionResult CreateStartupDenialResult(string actionName, string text)
    {
        // PlaybackInfo callers understand a typed error response and show a proper
        // "playback not allowed" dialog; other negotiation endpoints get a plain 403.
        if (actionName is "GetPlaybackInfo" or "GetPostedPlaybackInfo")
        {
            return new OkObjectResult(new PlaybackInfoResponse
            {
                MediaSources = Array.Empty<MediaSourceInfo>(),
                ErrorCode = PlaybackErrorCode.NotAllowed,
            });
        }

        return Forbidden(text);
    }

    private static string? GetClaim(ClaimsPrincipal? principal, string type)
        => principal?.Claims.FirstOrDefault(c => c.Type.Equals(type, StringComparison.OrdinalIgnoreCase))?.Value;

    private async Task<(Guid UserId, string DeviceId)?> ResolveIdentityAsync(HttpContext httpContext)
    {
        // 1. Claims stamped by Jellyfin's authentication handler (value names are
        //    stable strings; Jellyfin-UserId is a dashless GUID).
        if (string.Equals(GetClaim(httpContext.User, "Jellyfin-IsApiKey"), "True", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var deviceId = GetClaim(httpContext.User, "Jellyfin-DeviceId");
        if (Guid.TryParse(GetClaim(httpContext.User, "Jellyfin-UserId"), out var userId) && !userId.Equals(Guid.Empty))
        {
            return (userId, NormalizeDeviceId(httpContext, deviceId));
        }

        // 2. Jellyfin's authorization resolver (works on anonymous endpoints too;
        //    memoized per request by the server).
        var authorizationInfo = await _authorizationContext.GetAuthorizationInfo(httpContext).ConfigureAwait(false);
        if (authorizationInfo.IsApiKey)
        {
            return null;
        }

        if (!authorizationInfo.UserId.Equals(Guid.Empty))
        {
            return (authorizationInfo.UserId, NormalizeDeviceId(httpContext, authorizationInfo.DeviceId));
        }

        // 3. Legacy token carriers (X-Emby-Token, X-MediaBrowser-Token, the Emby
        //    authorization scheme, X-Emby-Authorization, ?api_key=) are ignored by the
        //    resolver on Jellyfin 12 (EnableLegacyAuthorization defaults to false there),
        //    but the token still identifies a device: look it up directly so those
        //    requests stay gated.
        var token = RequestTokens.Find(httpContext.Request.Headers, httpContext.Request.Query);
        if (!string.IsNullOrEmpty(token))
        {
            var device = _deviceManager.GetDevices(new DeviceQuery { AccessToken = token }).Items.FirstOrDefault();
            if (device is not null && !device.UserId.Equals(Guid.Empty))
            {
                return (device.UserId, NormalizeDeviceId(httpContext, device.DeviceId));
            }
        }

        return null;
    }

    private static string NormalizeDeviceId(HttpContext httpContext, string? deviceId)
    {
        // Prefer the deviceId embedded in the stream URL: cast receivers (Chromecast,
        // DLNA renderers) fetch bytes with the SENDER's token, and counting them
        // under the token's device would double-count one physical stream.
        var fromQuery = httpContext.Request.Query["deviceId"].FirstOrDefault();
        if (!string.IsNullOrEmpty(fromQuery))
        {
            return fromQuery;
        }

        return string.IsNullOrEmpty(deviceId) ? "(unknown-device)" : deviceId;
    }

    // A negotiation that names another device than the one its token belongs to comes from a
    // cast receiver, see CastReceiverRegistry.
    private void RememberCastReceiver(ResourceExecutingContext context, Guid userId, string deviceId)
    {
        try
        {
            var request = context.HttpContext.Request;
            var token = RequestTokens.Find(request.Headers, request.Query);
            if (!string.IsNullOrEmpty(token) && Guid.TryParse(GetItemId(context), out var itemId))
            {
                var tokenDevice = _deviceManager.GetDevices(new DeviceQuery { AccessToken = token }).Items.FirstOrDefault();
                _castReceivers.Remember(userId, tokenDevice?.DeviceId, deviceId, itemId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stream gate could not look for a cast receiver");
        }
    }

    // Only for requests that say nothing about their device but the token's owner.
    private string ResolveCastReceiver(ResourceExecutingContext context, Guid userId, string deviceId)
    {
        var request = context.HttpContext.Request;
        if (!string.IsNullOrEmpty(request.Query["deviceId"].FirstOrDefault())
            || !string.IsNullOrEmpty(request.Headers["Authorization"].FirstOrDefault())
            || !string.IsNullOrEmpty(request.Headers["X-Emby-Authorization"].FirstOrDefault())
            || !Guid.TryParse(GetItemId(context), out var itemId))
        {
            return deviceId;
        }

        return _castReceivers.Resolve(
            userId,
            deviceId,
            itemId,
            receiver => _sessionManager.Sessions.Any(s =>
                s.UserId.Equals(userId)
                && s.NowPlayingItem?.Id.Equals(itemId) == true
                && string.Equals(s.DeviceId, receiver, StringComparison.OrdinalIgnoreCase)));
    }

    private bool IsThemeMedia(ResourceExecutingContext context)
    {
        if (!context.RouteData.Values.TryGetValue("itemId", out var raw)
            || !Guid.TryParse(raw?.ToString(), out var itemId))
        {
            return false;
        }

        try
        {
            var item = _libraryManager.GetItemById(itemId);
            return item?.ExtraType is ExtraType.ThemeSong or ExtraType.ThemeVideo;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stream gate could not resolve item {ItemId}", itemId);
            return false;
        }
    }

    // Devices with live HTTP traffic are covered by the tracker regardless. Devices the
    // reactive limiter just stopped are left out: their client may keep a zombie
    // session alive (progress reports after Stop, no stopped report on error).
    private IReadOnlyCollection<string> GetPlayingDeviceIds(Guid userId)
        => PlayingSessions.GetPlayingDeviceIds(
            _sessionManager.Sessions,
            userId,
            DateTime.UtcNow,
            s => _enforcedDevices.IsEnforced(userId, PlayingSessions.StreamKey(s)));

    // The request's network is always passed on, so the slots know theirs when the rule is
    // turned on while people are watching.
    private NetworkCheck GetNetworkCheck(HttpContext httpContext, Guid userId)
    {
        var current = ClientNetwork.FromAddress(httpContext.Connection.RemoteIpAddress);
        return _limitManager.IsSingleNetwork(userId)
            ? new NetworkCheck(
                true,
                current,
                PlayingSessions.GetPlayingNetworks(
                    _sessionManager.Sessions,
                    userId,
                    DateTime.UtcNow,
                    s => _enforcedDevices.IsEnforced(userId, PlayingSessions.StreamKey(s))))
            : NetworkCheck.None with { Current = current };
    }

    private static (string Title, string Text) RenderMessage(MessageValues values, bool otherNetwork = false)
    {
        var configuration = Plugin.Instance?.Configuration;
        return (
            MessageTemplate.Render(configuration?.ResolvedMessageTitle ?? PluginConfiguration.DefaultMessageTitle, values),
            MessageTemplate.Render(configuration?.GetMessageText(otherNetwork) ?? PluginConfiguration.DefaultMessageText, values));
    }

    // Everything a denial does besides answering: resolve the message for this block, tag
    // the response, and (throttled) push the display message, the activity entry and the
    // webhook. Never throws: the denial itself must always go out.
    private (string Title, string Text) ReportBlocked(
        HttpContext httpContext,
        Guid userId,
        string deviceId,
        int limit,
        IReadOnlyCollection<string> playingDeviceIds,
        SlotDecision decision)
    {
        var otherNetwork = decision is SlotDecision.OtherNetwork or SlotDecision.MovedToOtherNetwork;
        var message = RenderMessage(MessageValues.Empty, otherNetwork);
        try
        {
            var userSessions = _sessionManager.Sessions.Where(s => s.UserId.Equals(userId)).ToList();
            var session = userSessions.FirstOrDefault(s => string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            var otherDevices = _tracker.GetHeldDevices(userId, playingDeviceIds)
                .Where(id => !string.Equals(id, deviceId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // The session (when the device has one) knows the friendly device name and
            // client; the token's claims are the fallback for anonymous media requests.
            var blocked = new BlockedStream(
                userId,
                session?.UserName ?? userSessions.Select(s => s.UserName).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? _userManager.GetUserById(userId)?.Username,
                deviceId,
                session?.DeviceName ?? GetClaim(httpContext.User, "Jellyfin-Device"),
                session?.Client ?? GetClaim(httpContext.User, "Jellyfin-Client"),
                httpContext.Connection.RemoteIpAddress?.ToString() ?? session?.RemoteEndPoint,
                limit,
                "HTTP gate",
                otherDevices.Count,
                MessageTemplate.DescribeDevices(otherDevices, userSessions),
                otherNetwork);

            message = RenderMessage(blocked.MessageValues, otherNetwork);
            NotifyDeviceThrottled(userId, deviceId, message);
            _activityLogger.LogBlocked(blocked);

            _webhookNotifier.NotifyBlocked(blocked);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stream gate could not report the block");
        }

        TagBlockedResponse(httpContext, message);
        return message;
    }

    private void NotifyDeviceThrottled(Guid userId, string deviceId, (string Title, string Text) message)
    {
        // Native apps get the server message (they cannot show the injected popup), web
        // clients only with ShowLimitPopup; see MessageTargets. Best effort, detached: denial
        // responses must not wait on message delivery.
        _ = Task.Run(() => _messenger.NotifyAsync(userId, deviceId, message.Title, message.Text, "gate"));
    }
}
