using System;
using System.Collections.Concurrent;

namespace GFC.BlazorServer.Services.Signage;

public sealed record SignageDeviceLiveState(
    int DeviceId,
    DateTime LastSeenUtc,
    string? VisibilityState,
    bool? WakeLockActive);

/// <summary>
/// Lightweight in-memory tracker for live browser visibility and wake-lock state
/// reported by /display TV screens on each poll. No DB migration required.
/// </summary>
public sealed class SignageDisplayStateService
{
    private readonly ConcurrentDictionary<int, SignageDeviceLiveState> _states = new();

    public void RecordPoll(int deviceId, string? visibilityState, bool? wakeLockActive)
    {
        var normalizedVis = string.IsNullOrWhiteSpace(visibilityState)
            ? null
            : visibilityState.Trim().ToLowerInvariant();

        _states[deviceId] = new SignageDeviceLiveState(
            deviceId,
            DateTime.UtcNow,
            normalizedVis,
            wakeLockActive);
    }

    public SignageDeviceLiveState? GetState(int deviceId)
    {
        return _states.TryGetValue(deviceId, out var state) ? state : null;
    }

    public void Remove(int deviceId)
    {
        _states.TryRemove(deviceId, out _);
    }
}
