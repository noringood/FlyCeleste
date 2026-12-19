using System.Reflection;
using Celeste;
using Microsoft.Xna.Framework;

namespace FlyCeleste;

internal readonly record struct SpringTarget(Vector2 Offset, Vector2 Launch, bool Useful) {
    internal string Direction => Launch.X switch { > 0 => "RIGHT", < 0 => "LEFT", _ => "UP" };
}

internal static class SpringVision {
    private static readonly FieldInfo? UsableByPlayer = typeof(Spring).GetField("playerCanUse", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static Vector2 LaunchDirection(Spring.Orientations orientation) => orientation switch {
        Spring.Orientations.Floor => -Vector2.UnitY,
        Spring.Orientations.WallLeft => new Vector2(1, -.58f),
        Spring.Orientations.WallRight => new Vector2(-1, -.58f),
        _ => Vector2.Zero
    };

    internal static SpringTarget? Observe(Level level, Player player, Vector2 destination, Span<float> sensors) {
        sensors.Clear();
        SpringTarget? nearest = null;
        float best = 88 * 88;
        foreach (var entity in level.Entities) {
            if (entity is not Spring { Collidable: true, Collider: not null } spring || UsableByPlayer?.GetValue(spring) is false) continue;
            Vector2 launch = LaunchDirection(spring.Orientation);
            if (launch == Vector2.Zero) continue;
            Vector2 offset = launch.X == 0
                ? new Vector2(spring.CenterX - player.CenterX, spring.Top - player.Bottom)
                : new Vector2((launch.X > 0 ? spring.Right : spring.Left) - player.CenterX, spring.CenterY - player.CenterY);
            float distance = offset.LengthSquared();
            if (distance >= best) continue;
            best = distance;
            bool aligns = launch.X == 0 ? destination.Y < -3 || offset.Y > 8 : launch.X * destination.X >= -4;
            bool approachable = launch.X == 0 ? offset.Y >= -27 : launch.X * offset.X <= 4;
            nearest = new SpringTarget(offset, launch, aligns && approachable && MathF.Abs(offset.X) <= 52 && MathF.Abs(offset.Y) <= 36);
        }
        if (nearest is { } target) {
            sensors[0] = 1;
            sensors[1] = Math.Clamp(target.Offset.X / 64, -1, 1);
            sensors[2] = Math.Clamp(target.Offset.Y / 48, -1, 1);
            sensors[3] = target.Launch.X;
            sensors[4] = target.Launch.Y;
        }
        return nearest;
    }
}
