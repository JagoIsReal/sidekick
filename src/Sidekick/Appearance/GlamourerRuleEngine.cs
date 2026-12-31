using Sidekick.Core;
using Sidekick.Locations;
using Sidekick.Rules;

namespace Sidekick.Appearance;

internal sealed class GlamourerRuleEngine(GlamourerSettings settings, RuleProfileSettings profiles, IGlamourerGateway glamourer)
{
    private sealed record Outfit(Guid Rule, Guid Design, string Baseline, string Applied);
    private sealed record Wetness(Guid Rule, bool WasWet);
    private sealed class Held
    {
        internal Outfit? Outfit;
        internal Wetness? Wetness;
    }

    private readonly Dictionary<(string Name, uint World), Held> held = [];
    private readonly RuleTimers timers = new();
    private ((string, uint) Actor, Guid Rule, Guid Design)? attempted;
    private ((string, uint) Actor, Guid Rule)? attemptedWetness;
    private bool retryRequested;
    private (string Name, uint World)? currentActor;
    internal int ActiveCount => held.Count;
    internal string? ActiveRuleName => currentActor is { } actor && held.TryGetValue(actor, out var current)
        ? string.Join(" - ", settings.Rules.Where(r => r.Id == current.Outfit?.Rule || r.Id == current.Wetness?.Rule)
            .Select(r => r.Name)) : null;
    internal int DeferredCount { get; private set; }
    internal bool CleanupPending { get; private set; }
    internal bool Skipped { get; private set; }
    internal void Retry()
    {
        attempted = null;
        attemptedWetness = null;
        retryRequested = true;
    }

    internal void Update(LocationSnapshot? context, bool release = false, long? now = null)
    {
        CleanupPending = false;
        Skipped = false;
        if (!release && context?.AppearanceBlocked == true) return;
        var character = glamourer.Character;
        timers.Begin(character, now ?? Environment.TickCount64);
        if (character is null || character.HomeWorldId == 0)
        {
            currentActor = null;
            DeferredCount = held.Count;
            return;
        }
        var actor = (character.DisplayName.ToUpperInvariant(), character.HomeWorldId);
        var explicitRetry = retryRequested;
        retryRequested = false;
        currentActor = actor;
        DeferredCount = held.Count(p => p.Key != actor);
        held.TryGetValue(actor, out var previous);
        GlamourerRule? desired = null;
        GlamourerRule? wet = null;
        if (!release && settings.Enabled && context?.Character is { } identity
            && identity.HomeWorldId == character.HomeWorldId
            && string.Equals(identity.DisplayName, character.DisplayName, StringComparison.OrdinalIgnoreCase))
        {
            // Both effects share the rule's clock but have independent priorities and baselines.
            foreach (var rule in settings.Rules.OrderBy(r => r.ProfileId.HasValue))
            {
                if (!rule.Enabled || !rule.IsValid || !profiles.Matches(rule.ProfileId, identity)) continue;
                var matches = rule.Conditions.Matches(context);
                if (!timers.Eligible(rule, matches, rule.DelaySeconds, rule.ReleaseDelaySeconds)) continue;
                if (rule.DesignId != Guid.Empty && (matches || previous?.Outfit?.Rule == rule.Id)) desired = rule;
                if (rule.ForceWetness && (matches || previous?.Wetness?.Rule == rule.Id)) wet = rule;
            }
        }
        if (desired is null) attempted = null;
        if (wet is null) attemptedWetness = null;
        if (previous is null)
        {
            if (desired is null && wet is null) return;
            if (held.Count >= RuleProfileSettings.MaxProfiles) { Skipped = true; return; }
            held[actor] = previous = new Held();
        }
        try
        {
            if (previous.Outfit is not null || desired is not null)
                UpdateOutfit(character, actor, previous, desired, explicitRetry);
            if (previous.Wetness is not null || wet is not null)
                UpdateWetness(character, actor, previous, wet, explicitRetry);
        }
        finally
        {
            if (previous.Outfit is null && previous.Wetness is null) held.Remove(actor);
        }
    }

    private void UpdateWetness(CharacterIdentity character, (string, uint) actor, Held current,
        GlamourerRule? desired, bool explicitRetry)
    {
        if (current.Wetness is null && desired is not null && attemptedWetness == (actor, desired.Id))
        {
            Skipped = true;
            return;
        }
        if (glamourer.ReadWetness(character) is not { } wet)
        {
            CleanupPending |= current.Wetness is not null;
            Skipped |= desired is not null;
            return;
        }
        if (current.Wetness is { } previous)
        {
            if (!wet)
            {
                // A manual change to the flag wins, even during the removal delay.
                current.Wetness = null;
                if (desired is null) return;
                if (!explicitRetry) { attemptedWetness = (actor, desired.Id); return; }
            }
            else if (desired is not null)
            {
                if (previous.Rule != desired.Id) current.Wetness = previous with { Rule = desired.Id };
                return;
            }
            else
            {
                if (previous.WasWet || glamourer.SetWetness(character, false)) current.Wetness = null;
                else CleanupPending = true;
                return;
            }
        }
        if (desired is null) return;
        attemptedWetness = (actor, desired.Id);
        if (!wet && !glamourer.SetWetness(character, true)) { Skipped = true; return; }
        current.Wetness = new Wetness(desired.Id, wet);
    }

    private void UpdateOutfit(CharacterIdentity character, (string, uint) actor, Held current,
        GlamourerRule? desired, bool explicitRetry)
    {
        var previous = current.Outfit;
        var observed = glamourer.Capture(character);
        if (observed is null)
        {
            CleanupPending = previous is not null;
            Skipped = desired is not null;
            return;
        }
        if (previous is not null && !GlamourerGateway.SameState(observed, previous.Applied))
        {
            // Never restore over a foreign change. An explicit retry adopts it as the new baseline.
            current.Outfit = null;
            previous = null;
            if (desired is null) return;
            if (!explicitRetry)
            {
                attempted = (actor, desired.Id, desired.DesignId);
                return;
            }
        }
        if (previous is not null)
        {
            if (desired is not null && previous.Rule == desired.Id && previous.Design == desired.DesignId) return;
            if (!glamourer.Restore(character, previous.Baseline))
            {
                CleanupPending = true;
                return;
            }
            current.Outfit = null;
            observed = glamourer.Capture(character);
        }
        if (desired is null || observed is null) return;
        var attempt = (actor, desired.Id, desired.DesignId);
        if (attempted == attempt)
        {
            Skipped = true;
            return;
        }
        attempted = attempt;
        if (!glamourer.Apply(character, desired.DesignId))
        {
            Skipped = true;
            return;
        }
        var applied = glamourer.Capture(character);
        if (applied is null)
            throw new InvalidOperationException("Glamourer did not provide state after applying a design.");
        current.Outfit = new Outfit(desired.Id, desired.DesignId, observed, applied);
    }
}
