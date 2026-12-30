using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Jellyfin.Plugin.StreamLimit.Gate;

/// <summary>
/// Remembers which cast receiver negotiated an item with the token of another device, so
/// the receiver's media requests are counted under the receiver only.
/// </summary>
/// <remarks>
/// The Chromecast receiver talks to the server with the phone's token and its own device id.
/// But its direct play URL only carries that token (<c>?api_key=</c>, no <c>deviceId</c>), so
/// the bytes looked like a stream of the phone, on top of the TV reported as playing: one cast
/// took two streams. The negotiation (PlaybackInfo) that comes right before the bytes is the
/// one request that names both devices.
/// </remarks>
public sealed class CastReceiverRegistry
{
    /// <summary>
    /// How long after its negotiation a receiver gets the item's requests before the server
    /// reports it as playing: the first bytes are fetched before the playback start report.
    /// </summary>
    public static readonly TimeSpan StartWindow = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a negotiation is remembered at most.
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<(Guid UserId, string TokenDeviceId, Guid ItemId), Negotiation> _negotiations = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="CastReceiverRegistry"/> class.
    /// </summary>
    /// <param name="clock">The time source.</param>
    public CastReceiverRegistry(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Gets the number of negotiations currently remembered (expired ones included until pruned).
    /// </summary>
    public int Count => _negotiations.Count;

    /// <summary>
    /// Records a playback negotiation. One made by the token's own device forgets the
    /// receiver: that device is now about to play the item itself.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="tokenDeviceId">The device the access token belongs to.</param>
    /// <param name="requestDeviceId">The device that sent the request.</param>
    /// <param name="itemId">The negotiated item.</param>
    public void Remember(Guid userId, string? tokenDeviceId, string? requestDeviceId, Guid itemId)
    {
        if (string.IsNullOrEmpty(tokenDeviceId) || string.IsNullOrEmpty(requestDeviceId))
        {
            return;
        }

        var key = Key(userId, tokenDeviceId, itemId);
        if (string.Equals(tokenDeviceId, requestDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            _negotiations.TryRemove(key, out _);
            return;
        }

        var now = _clock.GetUtcNow();
        _negotiations[key] = new Negotiation(requestDeviceId, now);

        // Opportunistic pruning keeps the map bounded.
        foreach (var entry in _negotiations)
        {
            if (now - entry.Value.At > Lifetime)
            {
                _negotiations.TryRemove(entry);
            }
        }
    }

    /// <summary>
    /// Finds the device a media request that only carries a token really comes from.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="tokenDeviceId">The device the access token belongs to.</param>
    /// <param name="itemId">The requested item.</param>
    /// <param name="isPlayingItem">Whether a device is reported as playing the item.</param>
    /// <returns>The receiver's device id, or <paramref name="tokenDeviceId"/> when no receiver plays the item.</returns>
    public string Resolve(Guid userId, string tokenDeviceId, Guid itemId, Func<string, bool> isPlayingItem)
    {
        if (!_negotiations.TryGetValue(Key(userId, tokenDeviceId, itemId), out var negotiation))
        {
            return tokenDeviceId;
        }

        var age = _clock.GetUtcNow() - negotiation.At;
        return age <= StartWindow || (age <= Lifetime && isPlayingItem(negotiation.ReceiverDeviceId))
            ? negotiation.ReceiverDeviceId
            : tokenDeviceId;
    }

    private static (Guid UserId, string TokenDeviceId, Guid ItemId) Key(Guid userId, string tokenDeviceId, Guid itemId)
        => (userId, tokenDeviceId.ToUpperInvariant(), itemId);

    private sealed record Negotiation(string ReceiverDeviceId, DateTimeOffset At);
}
