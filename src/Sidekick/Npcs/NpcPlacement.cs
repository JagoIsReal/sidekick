using System.Numerics;
using Sidekick.Relay;

namespace Sidekick.Npcs;

internal enum NpcTool { Move, Rotate, Scale }

// Projection of the three world axes at the NPC's centre, in pixels per yalm.
internal readonly record struct NpcAxes(Vector2 X, Vector2 Y, Vector2 Z)
{
    internal float PixelsPerYalm => MathF.Sqrt((X.LengthSquared() + Y.LengthSquared() + Z.LengthSquared()) * 0.5f);
    internal Vector2 Project(Vector3 direction) => X * direction.X + Y * direction.Y + Z * direction.Z;
    internal Vector3 Plane(Vector2 delta) =>
        new Vector3(Vector2.Dot(delta, X), Vector2.Dot(delta, Y), Vector2.Dot(delta, Z)) / MathF.Pow(PixelsPerYalm, 2);
}

internal sealed class NpcPlacement(Guid id, NpcTransform original, NpcTool tool, Vector3? head = null)
{
    private readonly float height = head is { } h && (h.Y - original.Position.Y) / original.Scale is > 0.3f and < 5f
        ? (h.Y - original.Position.Y) / original.Scale : 1.8f;

    internal Guid Id { get; } = id;
    internal NpcTransform Original { get; } = original;
    internal NpcTransform Preview { get; private set; } = original;
    internal NpcTransform Applied { get; set; } = original;
    internal NpcTool Tool { get; set; } = tool;
    internal bool Finished { get; private set; }
    internal Vector3 Center => Applied.Position + Vector3.UnitY * (height * Applied.Scale * 0.5f);

    internal static Vector3 Axis(int index) => index switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };

    internal void Drag(NpcTransform start, int axis, float amount, Vector3 planeDelta = default)
    {
        if (Finished || !float.IsFinite(amount)) return;
        static float Wrap(float angle) => MathF.IEEERemainder(angle, MathF.Tau);
        var next = Tool switch
        {
            NpcTool.Move => start with { Position = start.Position + (axis < 0 ? planeDelta : Axis(axis) * amount) },
            NpcTool.Scale => start with { Scale = Math.Clamp(start.Scale + amount, Protocol.MinScale, Protocol.MaxScale) },
            _ when axis == 0 => start with { Pitch = Wrap(start.Pitch + amount) },
            _ when axis == 1 => start with { Rotation = Wrap(start.Rotation + amount) },
            _ => start with { Roll = Wrap(start.Roll + amount) },
        };
        if (float.IsFinite(next.Position.X) && float.IsFinite(next.Position.Y) && float.IsFinite(next.Position.Z))
            Preview = next;
    }

    internal void Finish(bool confirm)
    {
        if (Finished) return;
        if (!confirm) Preview = Original;
        Finished = true;
    }
}
