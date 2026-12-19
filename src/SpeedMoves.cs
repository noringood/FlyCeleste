using Celeste;
using Microsoft.Xna.Framework;

namespace FlyCeleste;

internal enum Technique { Superdash, Hyperdash, Wavedash, Wallbounce }

internal sealed class SpeedMoves {
    private Move sequence;
    private int frame;
    internal Technique? Last { get; private set; }
    internal int Landed { get; private set; }
    internal bool Active => IsTechnique(sequence);
    internal Technique Current => Kind(sequence);

    internal static bool IsTechnique(Move move) => (byte)move >= (byte)Move.SuperRight;

    internal static Technique Kind(Move move) => (Technique)(((byte)move - (byte)Move.SuperRight) / 2);

    internal static Move Direction(Move move) => ((byte)move & 1) == 0 ? Move.Right : Move.Left;

    internal static bool CanStart(Move move, Player player) {
        if (player.Dashes <= 0) return false;
        int state = player.StateMachine.State;
        int sign = Direction(move) == Move.Right ? 1 : -1;
        bool Solid(int x, int y) => player.CollideCheck<Solid>(player.Position + new Vector2(x, y));
        Technique kind = Kind(move);
        if (kind == Technique.Wallbounce)
            return (state == Player.StNormal || state == Player.StClimb) && Solid(sign * 5, -7) && Solid(sign * 5, -15);
        if (state != Player.StNormal || !player.OnGround(2) || Solid(sign * 12, 0)) return false;
        if (kind != Technique.Wavedash) return true;
        // Leave enough floor for the downward dash to land before its jump window.
        return !Solid(sign * 10, -23) && player.OnGround(player.Position + new Vector2(sign * 28, 0), 5) &&
            player.OnGround(player.Position + new Vector2(sign * 36, 0), 5);
    }

    internal void Reset(bool all = false) {
        sequence = Move.None;
        frame = 0;
        if (all) {
            Last = null;
            Landed = 0;
        }
    }

    internal Move Begin(Move move) {
        sequence = move;
        Last = Kind(move);
        frame = 0;
        return Next();
    }

    internal void RegisterBoost() => Landed++;

    // Count gameplay frames. The caller holds the last input during dash freeze.
    internal Move Next() {
        Technique kind = Current;
        Move direction = Direction(sequence);
        int tick = frame++;
        Move buttons;
        int length;
        if (kind == Technique.Wavedash) {
            length = 25;
            buttons = tick switch {
                0 => direction,
                <= 6 => direction | Move.Jump,
                7 => direction,
                8 => direction | Move.Down | Move.Dash,
                < 18 => direction | Move.Down,
                _ => direction | Move.Jump
            };
        } else if (kind == Technique.Wallbounce) {
            length = 18;
            Move away = direction == Move.Right ? Move.Left : Move.Right;
            buttons = tick switch {
                0 => direction,
                1 => Move.Up | Move.Dash,
                < 10 => Move.Up,
                _ => away | Move.Jump
            };
        } else {
            length = 17;
            Move aim = kind == Technique.Hyperdash ? direction | Move.Down : direction;
            buttons = tick switch {
                0 => direction,
                1 => aim | Move.Dash,
                < 10 => aim,
                _ => direction | Move.Jump
            };
        }
        if (frame == length) sequence = Move.None;
        return buttons;
    }
}
