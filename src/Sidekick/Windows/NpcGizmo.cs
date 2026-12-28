using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using Sidekick.Npcs;

namespace Sidekick.Windows;

// Use the same game projection as the nameplates, including the GPose camera.
// Handles have a fixed screen size. Only the selected actor's draft is edited.
internal sealed class NpcGizmo(IGameGui gui)
{
    private static readonly uint[] Colors = [0xff5353ff, 0xff66e749, 0xffff993e];
    private const uint Outline = 0xee141414;
    private const int Segments = 72;
    private sealed record Drag(NpcPlacement Edit, NpcTool Tool, NpcTransform Start, int Axis,
        Vector2 Mouse, Vector2 Direction, NpcAxes Axes, float Radius);
    private Drag? drag;

    internal void Draw(NpcPlacement? edit)
    {
        if (edit == null || edit.Finished || drag?.Edit != edit || drag.Tool != edit.Tool ||
            !ImGui.IsMouseDown(ImGuiMouseButton.Left)) drag = null;
        if (edit == null || edit.Finished || !gui.WorldToScreen(edit.Center, out var center)) return;
        Vector2 Project(Vector3 axis) =>
            gui.WorldToScreen(edit.Center + axis * 0.05f, out var p, out _) ? (p - center) * 20 : default;
        var axes = new NpcAxes(Project(Vector3.UnitX), Project(Vector3.UnitY), Project(Vector3.UnitZ));
        var pixels = axes.PixelsPerYalm;
        if (!float.IsFinite(pixels) || pixels <= 0.01f) return;
        var ui = Ui.Scale;
        var radius = (edit.Tool == NpcTool.Rotate ? 68 : 86) * ui;
        var list = ImGui.GetForegroundDrawList();
        var mouse = ImGui.GetMousePos();
        var best = 9 * ui;
        var hit = -2;
        var direction = Vector2.Zero;
        var canPick = !ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) && !ImGui.IsAnyItemActive();

        void Hit(int index, Vector2 a, Vector2 b)
        {
            if (drag != null || !canPick) return;
            var edge = b - a;
            if (edge.LengthSquared() < 0.01f) return;
            var t = Math.Clamp(Vector2.Dot(mouse - a, edge) / edge.LengthSquared(), 0, 1);
            var d = Vector2.Distance(mouse, a + t * edge);
            if (d >= best) return;
            best = d;
            hit = index;
            direction = Vector2.Normalize(edge);
        }

        // Two passes keep dark outlines behind every coloured stroke.
        for (var pass = 0; pass < 2; pass++)
        {
            for (var axis = 0; axis < 3; axis++)
            {
                var selected = (drag?.Axis ?? hit) == axis;
                var color = pass == 0 ? Outline : Colors[axis];
                var stroke = (pass == 0 ? 6 : selected ? 4.5f : 3) * ui;
                if (edit.Tool == NpcTool.Rotate)
                {
                    var x = axes.Project(NpcPlacement.Axis((axis + 1) % 3)) * (radius / pixels);
                    var y = axes.Project(NpcPlacement.Axis((axis + 2) % 3)) * (radius / pixels);
                    var a = center + x;
                    for (var step = 1; step <= Segments; step++)
                    {
                        var (sin, cos) = MathF.SinCos(step * (MathF.Tau / Segments));
                        var b = center + cos * x + sin * y;
                        list.AddLine(a, b, color, stroke);
                        if (pass == 0) Hit(axis, a, b);
                        a = b;
                    }
                    continue;
                }

                var v = axes.Project(NpcPlacement.Axis(axis)) / pixels;
                // Keep an end-on axis accessible even when its projection is a dot.
                if (v.LengthSquared() < 0.025f) v = new Vector2(-0.4f, 0.4f);
                var dir = Vector2.Normalize(v);
                var tip = center + dir * (Math.Clamp(v.Length(), 0.58f, 1f) * radius);
                if (pass == 0) Hit(axis, center, tip);
                var pad = (pass == 0 ? 2 : 0) * ui;
                if (edit.Tool == NpcTool.Scale)
                {
                    list.AddLine(center, tip, color, stroke);
                    var box = new Vector2(5 * ui + pad);
                    list.AddRectFilled(tip - box, tip + box, color, ui);
                }
                else
                {
                    var basePoint = tip - dir * (13 * ui + pad);
                    var normal = new Vector2(-dir.Y, dir.X) * (6 * ui + pad);
                    list.AddLine(center, basePoint, color, stroke);
                    list.AddTriangleFilled(tip + dir * pad, basePoint + normal, basePoint - normal, color);
                }
            }
        }

        if (edit.Tool == NpcTool.Move && canPick && Vector2.Distance(mouse, center) <= 9 * ui) hit = -1;
        list.AddCircleFilled(center, 7 * ui, Outline, 24);
        list.AddCircleFilled(center, 4.5f * ui, (drag?.Axis ?? hit) == -1 ? 0xff66e4ff : 0xffffffff, 24);
        if (hit == -2 && drag == null) return;
        ImGui.SetNextFrameWantCaptureMouse(true);
        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        if (drag == null && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            drag = new Drag(edit, edit.Tool, edit.Preview, hit, mouse, direction, axes, radius);
        if (drag is not { } held) return;
        var delta = mouse - held.Mouse;
        var distance = Vector2.Dot(delta, held.Direction);
        var amount = edit.Tool switch
        {
            NpcTool.Move => distance / held.Axes.PixelsPerYalm,
            NpcTool.Scale => held.Start.Scale * distance / held.Radius,
            _ => distance / held.Radius,
        };
        edit.Drag(held.Start, held.Axis, amount, held.Axes.Plane(delta));
    }
}
