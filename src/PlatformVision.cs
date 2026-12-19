using System.Reflection;
using Celeste;
using Microsoft.Xna.Framework;
using Monocle;

namespace FlyCeleste;

internal sealed class PlatformVision {
    private const float JumpSpeed = 105, Gravity = 900, JumpHold = .20f, RunSpeed = 90, LookAhead = .70f;
    private static readonly float[] WaitOptions = [0, .12f, .24f];
    private static readonly FieldInfo? StartField = typeof(MovingPlatform).GetField("start", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? EndField = typeof(MovingPlatform).GetField("end", BindingFlags.Instance | BindingFlags.NonPublic);
    private sealed class Motion(Platform platform, int frame) {
        internal int LastSeen = frame;
        internal Vector2 Position = platform.ExactPosition;
        internal Vector2 Velocity;
        internal bool Moved;
        internal Tween? Cycle = (platform as MovingPlatform)?.Get<Tween>();
        internal Vector2? Start = platform is MovingPlatform ? (Vector2?)StartField?.GetValue(platform) : null;
        internal Vector2? End = platform is MovingPlatform ? (Vector2?)EndField?.GetValue(platform) : null;

        internal Vector2 Predict(float time) {
            if (Cycle is { Active: true, Mode: Tween.TweenMode.YoyoLooping, Easer: not null } cycle &&
                cycle.Duration > 0 && Start is Vector2 start && End is Vector2 end) {
                float phase = 1 - cycle.TimeLeft / cycle.Duration + time / cycle.Duration;
                bool reverse = cycle.Reverse;
                if (phase >= 1) { phase -= 1; reverse = !reverse; }
                float eased = cycle.Easer(reverse ? 1 - Math.Clamp(phase, 0, 1) : Math.Clamp(phase, 0, 1));
                return Vector2.Lerp(start, end, eased) - Vector2.Lerp(start, end, cycle.Eased);
            }
            // Short horizon for platforms whose controls or endpoints are unknown.
            return Velocity * MathF.Min(time, .42f);
        }
    }

    internal sealed record Landing(Platform Platform, Vector2 Target, Vector2 Velocity, float Flight, float Wait);
    private readonly Dictionary<Platform, Motion> tracks = [];
    private readonly List<Platform> expired = [];
    private Platform? airborneTarget;
    private float airborneTime;
    private bool leftGround;
    internal Landing? Target { get; private set; }
    internal int Landings { get; private set; }
    internal bool HasCommitment => airborneTarget != null;
    internal bool Visible { get; private set; }

    internal void Reset(bool all = false) {
        tracks.Clear();
        airborneTarget = null;
        Target = null;
        Visible = false;
        if (all) Landings = 0;
    }

    internal void Sample(Level level, int frame, float dt) {
        if (dt <= 0) return;
        Sample(level.Tracker.GetEntities<Solid>(), frame, dt);
        Sample(level.Tracker.GetEntities<JumpThru>(), frame, dt);
        expired.Clear();
        foreach (var pair in tracks)
            if (pair.Value.LastSeen != frame) expired.Add(pair.Key);
        foreach (Platform platform in expired) tracks.Remove(platform);
    }

    private void Sample(List<Entity> entities, int frame, float dt) {
        foreach (Entity entity in entities) {
            if (entity is not Platform { Collidable: true, Collider: not null } platform || platform is SolidTiles) continue;
            if (!tracks.TryGetValue(platform, out Motion? sample)) {
                tracks.Add(platform, new Motion(platform, frame));
                continue;
            }
            Vector2 shift = platform.ExactPosition - sample.Position;
            Vector2 velocity = shift.LengthSquared() > 36 * 36 ? Vector2.Zero : shift / dt;
            sample.Velocity = Vector2.Dot(velocity, sample.Velocity) < 0 ? velocity : Vector2.Lerp(sample.Velocity, velocity, .38f);
            sample.Moved |= shift.LengthSquared() > .04f;
            sample.Position = platform.ExactPosition;
            sample.LastSeen = frame;
        }
    }

    internal void Observe(Player player, Vector2 destination, Span<float> sensors) {
        Target = null;
        Platform? closest = null;
        Motion? closestMotion = null;
        float nearest = 130 * 130, best = float.PositiveInfinity;
        bool grounded = player.StateMachine.State == Player.StNormal && player.OnGround(2);
        foreach ((Platform platform, Motion motion) in tracks) {
            if (motion.Cycle == null && !motion.Moved && platform is not (ZipMover or MoveBlock or SwapBlock or SinkingPlatform)) continue;
            Vector2 relative = platform.TopCenter - player.BottomCenter;
            float proximity = relative.LengthSquared();
            if (proximity > 130 * 130) continue;
            if (proximity < nearest) { closest = platform; closestMotion = motion; nearest = proximity; }
            if (!grounded || IsRiding(player, platform) || relative.Y is < -48 or > 62) continue;
            // A timed jump is useful across open space. A platform near flat, safe ground can be ignored.
            float direction = MathF.Sign(relative.X);
            if (MathF.Abs(relative.X) > 16 && MathF.Sign(destination.X) != 0 && direction != MathF.Sign(destination.X)) continue;
            if (MathF.Abs(relative.X) > 20 && relative.Y > -8 && player.OnGround(player.Position + new Vector2(direction * 18, 0), 5)) continue;
            foreach (float wait in WaitOptions) {
                Landing? candidate = TryLanding(player, platform, motion, wait);
                if (candidate == null) continue;
                float cost = wait * 110 + candidate.Flight * 22 + Vector2.Distance(candidate.Target, player.BottomCenter + destination) * .18f;
                if (cost >= best) continue;
                Target = candidate;
                best = cost;
            }
        }

        sensors.Clear();
        if (Target is { } plan) { closest = plan.Platform; closestMotion = tracks[plan.Platform]; }
        Visible = closest != null;
        if (closest == null || closestMotion == null) return;
        Vector2 future = Target?.Target ?? closest.TopCenter + closestMotion.Predict(.28f);
        Vector2 offset = future - player.BottomCenter;
        Vector2 predictedVelocity = Target?.Velocity ?? (closestMotion.Predict(.12f) - closestMotion.Predict(.04f)) / .08f;
        sensors[0] = 1;
        sensors[1] = Math.Clamp(offset.X / 100, -1, 1);
        sensors[2] = Math.Clamp(offset.Y / 60, -1, 1);
        sensors[3] = Math.Clamp(predictedVelocity.X / 180, -1, 1);
        sensors[4] = Math.Clamp(predictedVelocity.Y / 180, -1, 1);
        sensors[5] = Target is { } landing ? (landing.Wait == 0 ? 1 : -landing.Wait / .24f) : 0;
    }

    private static Landing? TryLanding(Player player, Platform platform, Motion motion, float wait) {
        float previous = float.NegativeInfinity;
        for (float flight = .28f; flight <= LookAhead; flight += 1f / 60) {
            Vector2 point = platform.TopCenter + motion.Predict(wait + flight);
            float afterHold = flight - JumpHold;
            float feet = player.Bottom - JumpSpeed * flight + .5f * Gravity * afterHold * afterHold;
            float vertical = feet - point.Y;
            bool crossing = previous < 0 && vertical >= 0 && Gravity * afterHold > JumpSpeed;
            previous = vertical;
            if (!crossing) continue;
            float dx = point.X - player.CenterX;
            float reach = MathF.Max(0, flight - .065f) * RunSpeed + platform.Width * .5f - 3;
            Vector2 currentSurface = player.Position + (platform.TopCenter - player.BottomCenter) - Vector2.UnitY;
            if (player.CollideCheck<Spikes>(currentSurface)) return null;
            if (MathF.Abs(dx) > reach || !SafeArc(player, point, flight)) return null;
            Vector2 velocity = (motion.Predict(wait + flight + .04f) - motion.Predict(wait + flight - .04f)) / .08f;
            return new Landing(platform, point, velocity, flight, wait);
        }
        return null;
    }

    private static bool SafeArc(Player player, Vector2 target, float flight) {
        float dx = target.X - player.CenterX;
        for (int i = 1; i <= 6; i++) {
            float part = i / 6f;
            float time = part * flight;
            float afterHold = MathF.Max(0, time - JumpHold);
            float y = -JumpSpeed * time + .5f * Gravity * afterHold * afterHold;
            if (i == 6) y = target.Y - player.Bottom - 1;
            Vector2 sample = player.Position + new Vector2(dx * part, y);
            if (player.CollideCheck<SolidTiles>(sample) || player.CollideCheck<Spikes>(sample)) return false;
        }
        return true;
    }

    internal void Commit(Landing landing) {
        airborneTarget = landing.Platform;
        airborneTime = 0;
        leftGround = false;
    }

    internal Move? Steer(Player player, float dt) {
        if (airborneTarget == null) return null;
        airborneTime += dt;
        if (!tracks.TryGetValue(airborneTarget, out Motion? motion) || player.StateMachine.State != Player.StNormal || airborneTime > LookAhead + .12f) {
            airborneTarget = null;
            return null;
        }
        if (!player.OnGround(1)) leftGround = true;
        else if (leftGround && player.Speed.Y >= -1) {
            if (IsRiding(player, airborneTarget) || OnSurface(player, airborneTarget)) Landings++;
            airborneTarget = null;
            return null;
        } else if (!leftGround && airborneTime > .09f) {
            airborneTarget = null;
            return null;
        }
        Vector2 point = airborneTarget.TopCenter + motion.Predict(Math.Clamp((airborneTarget.Top - player.Bottom) / Math.Max(80, player.Speed.Y), .06f, .22f));
        float dx = point.X - player.CenterX;
        Move steering = MathF.Abs(dx) <= 3 ? Move.None : dx > 0 ? Move.Right : Move.Left;
        return steering | (airborneTime < JumpHold ? Move.Jump : Move.None);
    }

    private static bool IsRiding(Player player, Platform platform) =>
        platform is Solid solid ? player.IsRiding(solid) : platform is JumpThru jumpThru && player.IsRiding(jumpThru);

    private static bool OnSurface(Player player, Platform platform) =>
        MathF.Abs(player.Bottom - platform.Top) <= 2 && player.Right > platform.Left && player.Left < platform.Right;
}
