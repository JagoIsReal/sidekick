using Sidekick.Core;

namespace Sidekick.Rules;

// Only stable samples advance the decision. Elapsed time is monotonic, including loading screens.
internal sealed class RuleTimers
{
    private readonly record struct State(Guid Scope, long Since, bool Active, bool Leaving);
    private Dictionary<object, State> previous = new(ReferenceEqualityComparer.Instance);
    private Dictionary<object, State> current = new(ReferenceEqualityComparer.Instance);
    private CharacterIdentity? character;
    private long now;

    // The editor replaces a rule on save. Entries absent from the next pass (deleted,
    // disabled, edited or out of profile) cannot leave behind a delayed action.
    internal void Begin(CharacterIdentity? actor, long timestamp)
    {
        (previous, current) = (current, previous);
        current.Clear();
        if (actor != character) previous.Clear();
        character = actor;
        now = timestamp;
    }

    internal bool Eligible(object rule, bool matches, int delay, int releaseDelay, Guid scope = default)
    {
        if (delay == 0 && releaseDelay == 0) return matches;
        var known = previous.TryGetValue(rule, out var state) && state.Scope == scope;
        if (matches)
        {
            var since = known ? state.Since : now;
            var ready = known && state.Active || now - since >= delay * 1000L;
            current[rule] = new State(scope, since, ready, false);
            return ready;
        }
        if (!known || !state.Active || releaseDelay == 0) return false;
        var left = state.Leaving ? state.Since : now;
        if (now - left >= releaseDelay * 1000L) return false;
        current[rule] = new State(scope, left, true, true);
        return true;
    }
}
