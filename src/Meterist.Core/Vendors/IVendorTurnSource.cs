using Meterist.Core.Models;

namespace Meterist.Core.Vendors;

/// <summary>
/// What a turn source read for a window: the turns, plus counts of what it could not use and warnings for the person running it.
/// The turns hold a user identity and, when the tenant's prompt capture is on, prompt text: never log or print them. The counts and
/// warnings are safe to show: they name no user, prompt or id.
/// </summary>
public sealed class TurnFetch
{
    public required IReadOnlyList<AssistantTurn> Turns { get; init; }

    /// <summary>Plain-text warnings (logging off, prompts replaced by a placeholder, settings unreadable). No user, prompt or id in any.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Turns found in the vendor's log with no matching trace, so their calls, tokens and steps are unknown.</summary>
    public int UntracedTurns { get; init; }

    /// <summary>Traces with no turn in the window (another app's, or outside it). Not stored.</summary>
    public int UnmatchedTraces { get; init; }

    /// <summary>Log entries that repeated a turn already seen; their fields were combined into one.</summary>
    public int DuplicateEntries { get; init; }

    /// <summary>Log entries left out because an id they need was blank or too long, or they could not be read.</summary>
    public int SkippedEntries { get; init; }

    /// <summary>Turns whose log entry named no user.</summary>
    public int TurnsWithoutUser { get; init; }

    /// <summary>With prompt capture on, turns whose prompt was replaced by a placeholder (content logging off).</summary>
    public int ElidedPrompts { get; init; }
}

/// <summary>
/// A vendor's assistant turns (what was asked, which model ran, the calls behind it) for a window, for evaluating how the assistant
/// chooses its model. Optional per vendor, like the other seams, and separate from spend extraction: it is run on its own, and
/// turns are keyed by the vendor's own trace id, so reading a window twice is safe. Implementations resolve their own credentials,
/// read only, and must return the complete window or throw: a silently truncated window would look like turns that never happened.
/// </summary>
public interface IVendorTurnSource
{
    Guid VendorId { get; }

    /// <summary>The turns the vendor logged in [<paramref name="since"/>, <paramref name="until"/>) (UTC). The run label is applied to each.</summary>
    Task<TurnFetch> FetchTurnsAsync(
        string tenantId, DateTime since, DateTime until, string? runLabel, CancellationToken cancellationToken = default);
}
