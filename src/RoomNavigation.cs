using Celeste;
using Microsoft.Xna.Framework;

namespace FlyCeleste;

internal sealed class RoomNavigation {
    private const int Spacing = 4;
    private static readonly (int X, int Y)[] Neighbors = [(1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1)];
    private readonly Rectangle bounds;
    private readonly int width, height;
    private readonly float[] distance;
    private readonly bool[] free;

    internal RoomNavigation(Player player, Rectangle bounds, Vector2 exit) {
        this.bounds = bounds;
        width = Math.Max(1, (bounds.Width + Spacing - 1) / Spacing);
        height = Math.Max(1, (bounds.Height + Spacing - 1) / Spacing);
        distance = new float[width * height];
        free = new bool[distance.Length];
        Array.Fill(distance, float.PositiveInfinity);
        var queue = new PriorityQueue<int, float>();
        for (int node = 0; node < free.Length; node++) {
            Vector2 point = Point(node);
            free[node] = !player.CollideCheck<SolidTiles>(point) && !player.CollideCheck<Spikes>(point);
            if (!free[node]) continue;
            float seedDistance = Vector2.Distance(point, exit);
            if (seedDistance > 26) continue;
            distance[node] = seedDistance;
            queue.Enqueue(node, seedDistance);
        }
        while (queue.TryDequeue(out int node, out float cost)) {
            if (cost > distance[node]) continue;
            foreach (int other in Adjacent(node)) {
                float next = cost + (Point(other) - Point(node)).Length();
                if (next >= distance[other]) continue;
                distance[other] = next;
                queue.Enqueue(other, next);
            }
        }
    }

    internal bool TrySteer(Vector2 position, out Vector2 direction, out float remaining) {
        int centerX = (int)MathF.Round((position.X - bounds.Left) / Spacing);
        int centerY = (int)MathF.Round((position.Y - bounds.Top) / Spacing);
        int nearest = -1;
        float proximity = float.PositiveInfinity;
        for (int y = Math.Max(0, centerY - 1); y <= Math.Min(height - 1, centerY + 1); y++) {
            for (int x = Math.Max(0, centerX - 1); x <= Math.Min(width - 1, centerX + 1); x++) {
                int node = x + y * width;
                if (!float.IsFinite(distance[node])) continue;
                float offset = Vector2.DistanceSquared(Point(node), position);
                if (offset >= proximity) continue;
                nearest = node;
                proximity = offset;
            }
        }
        direction = Vector2.Zero;
        remaining = 0;
        if (nearest < 0) return false;
        remaining = distance[nearest];
        int target = nearest;
        for (int step = 0; step < 5; step++) {
            int next = target;
            foreach (int other in Adjacent(target))
                if (distance[other] < distance[next]) next = other;
            if (next == target) break;
            target = next;
        }
        direction = Point(target) - position;
        return target != nearest && direction.LengthSquared() > 4;
    }

    private Vector2 Point(int node) => new(bounds.Left + node % width * Spacing, bounds.Top + node / width * Spacing);

    private IEnumerable<int> Adjacent(int node) {
        int x = node % width, y = node / width;
        foreach ((int dx, int dy) in Neighbors) {
            int nx = x + dx, ny = y + dy;
            if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;
            int other = nx + ny * width;
            if (!free[other] || dx != 0 && dy != 0 && (!free[nx + y * width] || !free[x + ny * width])) continue;
            yield return other;
        }
    }
}
