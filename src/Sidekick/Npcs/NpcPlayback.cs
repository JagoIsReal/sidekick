namespace Sidekick.Npcs;

// One selection per live actor. Native loops keep running without repeated IPC or emote calls.
internal sealed class NpcPlayback
{
    internal ushort Emote { get; private set; }
    internal int? Pose { get; private set; }
    internal bool Looping { get; private set; }
    private long nextCheck;

    internal void Started(ushort emote, int? pose, long now)
    {
        Emote = emote;
        Pose = pose;
        Looping &= emote != 0 && pose == null;
        nextCheck = now + 600;
    }

    internal void SetLoop(bool enabled) => Looping = enabled && Emote != 0 && Pose == null;

    internal void Reset()
    {
        Emote = 0;
        Pose = null;
        Looping = false;
        nextCheck = 0;
    }

    internal bool CheckDue(long now)
    {
        if (!Looping || now < nextCheck) return false;
        nextCheck = now + 150;
        return true;
    }
}
