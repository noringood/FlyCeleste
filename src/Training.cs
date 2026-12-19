using System.Text.Json;

namespace FlyCeleste;

[Flags]
internal enum Move : byte {
    None = 0, Left = 1, Right = 2, Up = 4, Down = 8, Jump = 16, Dash = 32, Grab = 64,
    SuperRight = 128, SuperLeft, HyperRight, HyperLeft, WaveRight, WaveLeft, WallRight, WallLeft
}

internal enum AttemptResult { Clear, Death, Timeout, WrongExit, Interrupted }

internal sealed class RoomMemory {
    public float[] Weights { get; set; } = new float[Training.Actions.Length * FlyNetwork.Features];
    public Dictionary<string, byte[]> Routes { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, RoomTimes> Times { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ExplorationMemory> Exploration { get; set; } = new(StringComparer.Ordinal);
    public RoomPoint? BestPoint { get; set; }
    public int Attempts { get; set; }
}

internal sealed record Visit(byte[] Path, float Distance, float Height, int Seen);
internal sealed record RoomPoint(float X, float Y, float Distance);

internal sealed class ExplorationMemory {
    public Dictionary<long, Visit> Cells { get; set; } = [];
    public int RouteFailures { get; set; }
}

internal sealed class RoomTimes {
    public int LastFrames { get; set; }
    public int BestFrames { get; set; }
}

internal sealed class LearningProgress {
    public int Runs { get; set; }
    public int Completed { get; set; }
    public int ChapterAttempts { get; set; }
    public int RoomsCleared { get; set; }
    public int Deaths { get; set; }
    public RoomTimes ChapterTime { get; set; } = new();
    public Dictionary<string, RoomMemory> Rooms { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class SharedSkills {
    public float[] Weights { get; set; } = new float[Training.Actions.Length * FlyNetwork.Features];
    public long Updates { get; set; }

    internal static SharedSkills Load(string file) {
        if (!File.Exists(file)) return new SharedSkills();
        var skills = JsonSerializer.Deserialize<SharedSkills>(File.ReadAllText(file));
        if (skills == null)
            throw new InvalidDataException("Invalid FlyCeleste shared skills file.");
        skills.Weights = Training.UpgradeWeights(skills.Weights);
        return skills;
    }

    internal void SeedFrom(IEnumerable<RoomMemory> rooms) {
        if (Updates != 0 || Weights.Any(weight => weight != 0)) return;
        RoomMemory[] learned = rooms.Where(room => room.Routes.Count > 0).ToArray();
        if (learned.Length == 0) return;
        for (int i = 0; i < Weights.Length; i++)
            Weights[i] = .5f * learned.Average(room => room.Weights[i]);
    }
}

internal sealed class Training {
    private const int OriginalActionCount = 21;
    internal const int RoomClearPoints = 100;
    internal const int DeathPoints = 25;
    private const int TraceLength = 24;
    private const int ArchiveLimit = 192;
    internal static readonly Move[] Actions = [
        Move.None, Move.Right, Move.Left, Move.Right | Move.Jump, Move.Left | Move.Jump, Move.Jump,
        Move.Right | Move.Dash, Move.Left | Move.Dash, Move.Up | Move.Dash,
        Move.Right | Move.Up | Move.Dash, Move.Left | Move.Up | Move.Dash,
        Move.Right | Move.Down | Move.Dash, Move.Left | Move.Down | Move.Dash, Move.Down | Move.Dash,
        Move.Right | Move.Grab | Move.Up, Move.Left | Move.Grab | Move.Up,
        Move.Right | Move.Grab | Move.Jump, Move.Left | Move.Grab | Move.Jump, Move.Grab, Move.Down, Move.Up,
        Move.SuperRight, Move.SuperLeft, Move.HyperRight, Move.HyperLeft,
        Move.WaveRight, Move.WaveLeft, Move.WallRight, Move.WallLeft
    ];
    private sealed record Decision(float[] Features, int Action);
    private readonly Random random;
    private readonly bool timed;
    private readonly LearningProgress progress;
    private readonly SharedSkills skills;
    private readonly HashSet<(string Room, string Spawn)> started = [];
    private readonly List<byte> path = [];
    private readonly Queue<Decision> trace = new(TraceLength);
    private readonly Dictionary<(long Cell, int Action), int> blockedActions = [];
    private Decision? lastDecision;
    private long lastCell;
    private float lastDistance;
    private byte[] prefix = [];
    private bool knownRoute;
    private RoomMemory? memory, currentRoom;
    private ExplorationMemory? exploration;
    internal int Steps => path.Count;
    internal bool Active => memory != null;
    internal int Attempts { get; private set; }
    internal int Wins { get; private set; }
    internal int Deaths { get; private set; }
    internal long Score => (long)Wins * RoomClearPoints - (long)Deaths * DeathPoints;
    internal long TotalScore => (long)progress.RoomsCleared * RoomClearPoints - (long)progress.Deaths * DeathPoints;
    internal AttemptResult? LastResult { get; private set; }
    internal float LastReward { get; private set; }
    internal int LastCreditCount { get; private set; }
    internal int Updates { get; private set; }
    internal float Closest { get; private set; } = float.PositiveInfinity;
    internal Dictionary<string, RoomMemory> Rooms => progress.Rooms;
    internal int Runs => progress.Runs;
    internal int Completions => progress.Completed;
    internal int TotalAttempts { get; private set; }
    internal int ChapterAttempts => progress.ChapterAttempts;
    internal RoomTimes ChapterTime => progress.ChapterTime;
    internal int RestoredCells { get; }
    internal int RestoredRoutes { get; }
    internal int ArchivedCells => exploration?.Cells.Count ?? 0;
    internal int ReplaySteps { get; private set; }
    internal long SharedUpdates => skills.Updates;
    internal bool ClearedCurrentRoom => memory?.Routes.Count > 0;

    internal Training(string file, int seed, bool timed = false, string? seedFile = null, SharedSkills? sharedSkills = null) {
        random = new Random(seed);
        this.timed = timed;
        skills = sharedSkills ?? new SharedSkills();
        progress = File.Exists(file)
            ? JsonSerializer.Deserialize<LearningProgress>(File.ReadAllText(file)) ?? new LearningProgress()
            : new LearningProgress();
        if (!File.Exists(file) && seedFile != null && File.Exists(seedFile) &&
            JsonSerializer.Deserialize<LearningProgress>(File.ReadAllText(seedFile)) is { } seedProgress) {
            progress.Rooms = seedProgress.Rooms;
            foreach (RoomMemory learned in Rooms.Values) learned.Attempts = 0;
        }
        foreach (RoomMemory room in Rooms.Values) {
            room.Weights = UpgradeWeights(room.Weights);
            if (room.Routes.Values.Any(route => route.Length > 800 || route.Any(action => action >= Actions.Length)))
                throw new InvalidDataException("Invalid FlyCeleste learning file.");
        }
        foreach (ExplorationMemory saved in Rooms.Values.SelectMany(room => room.Exploration.Values)) {
            foreach (long cell in saved.Cells.Where(pair => pair.Value.Path.Length is 0 or >= 240 ||
                     pair.Value.Path.Any(action => action >= Actions.Length)).Select(pair => pair.Key).ToArray())
                saved.Cells.Remove(cell);
            TrimArchive(saved.Cells, ArchiveLimit);
        }
        skills.SeedFrom(Rooms.Values);
        RestoredRoutes = Rooms.Values.Sum(room => room.Routes.Count);
        RestoredCells = Rooms.Values.Sum(room => room.Exploration.Values.Sum(saved => saved.Cells.Count));
        progress.Runs++;
        TotalAttempts = Rooms.Values.Sum(room => room.Attempts);
    }

    internal static float[] UpgradeWeights(float[]? weights) {
        if (weights == null || weights.Any(value => !float.IsFinite(value)))
            throw new InvalidDataException("Invalid FlyCeleste movement weights.");
        if (weights.Length == Actions.Length * FlyNetwork.Features) return weights;
        if (weights.Length != Actions.Length * FlyNetwork.LegacyFeatures &&
            weights.Length != OriginalActionCount * FlyNetwork.LegacyFeatures)
            throw new InvalidDataException("Unsupported FlyCeleste movement weight dimensions.");
        var expanded = new float[Actions.Length * FlyNetwork.Features];
        for (int action = 0; action < weights.Length / FlyNetwork.LegacyFeatures; action++)
            Array.Copy(weights, action * FlyNetwork.LegacyFeatures, expanded, action * FlyNetwork.Features, FlyNetwork.LegacyFeatures);
        return expanded;
    }

    internal void Begin(string room, string spawn, bool exploreKnown = true) {
        if (!Rooms.TryGetValue(room, out RoomMemory? nextRoom)) Rooms[room] = nextRoom = new RoomMemory();
        if (currentRoom != nextRoom) blockedActions.Clear();
        memory = currentRoom = nextRoom;
        if (!memory.Exploration.TryGetValue(spawn, out exploration)) memory.Exploration[spawn] = exploration = new ExplorationMemory();
        bool firstAttempt = started.Add((room, spawn));
        path.Clear();
        lastDecision = null;
        trace.Clear();
        knownRoute = memory.Routes.TryGetValue(spawn, out byte[]? route) &&
            exploration.RouteFailures < 2 && (firstAttempt || !timed || !exploreKnown || random.NextDouble() < .85);
        prefix = knownRoute ? route! : [];
        if (!firstAttempt && timed && exploreKnown && knownRoute && prefix.Length > 0 && random.NextDouble() < .88) {
            // Keep the record intact while exploring a different continuation from it.
            int first = random.NextDouble() < .5 ? prefix.Length / 2 : 0;
            prefix = prefix[..random.Next(first, prefix.Length)];
        }
        if (!knownRoute && exploration.Cells.Count > 0 && (firstAttempt || random.NextDouble() < .88)) {
            // Returning to a previously reached position gives exploration a useful starting point.
            Visit[] choices = exploration.Cells.Values.OrderBy(v => VisitPriority(v) + (firstAttempt ? 0 : random.NextDouble() * 75))
                .Take(8).ToArray();
            byte[] best = choices[firstAttempt ? 0 : random.Next(choices.Length)].Path;
            prefix = firstAttempt ? best : best[..Math.Max(0, best.Length - random.Next(0, 4))];
        }
        ReplaySteps = prefix.Length;
        Attempts++;
        TotalAttempts++;
        memory.Attempts++;
    }

    internal void CompleteRun() => progress.Completed++;

    internal void BeginChapterAttempt() => progress.ChapterAttempts++;

    internal void CompleteChapterAttempt(int frames) {
        CompleteRun();
        progress.ChapterTime.LastFrames = frames;
        if (progress.ChapterTime.BestFrames == 0 || frames < progress.ChapterTime.BestFrames)
            progress.ChapterTime.BestFrames = frames;
    }

    internal RoomTimes? GetTimes(string room, string spawn) =>
        Rooms.TryGetValue(room, out RoomMemory? saved) ? saved.Times.GetValueOrDefault(spawn) : null;

    internal RoomPoint? GetBestPoint(string room) => Rooms.GetValueOrDefault(room)?.BestPoint;

    internal void RecordPosition(float x, float y, float distance) {
        if (memory != null && (memory.BestPoint == null || distance + .2f < memory.BestPoint.Distance))
            memory.BestPoint = new RoomPoint(x, y, distance);
    }

    internal static float TimeBonus(int frames, float referenceFrames = 240) =>
        4 * (referenceFrames / (referenceFrames + frames));

    internal void Replan() {
        prefix = [];
        ReplaySteps = 0;
        if (lastDecision != null) UpdateValue(lastDecision, -.16f, transferRate: 0);
        DiscardDeadEnd();
    }

    internal void RegisterBlockedAction() {
        if (lastDecision == null) return;
        if (blockedActions.Count >= 4096) blockedActions.Clear();
        var key = (lastCell, lastDecision.Action);
        blockedActions[key] = Math.Min(4, blockedActions.GetValueOrDefault(key) + 1);
        if (ReplaySteps > 0) Replan();
    }

    internal Move Decide(float[] features, long cell, float distance, float height, float[] prior, bool canDash) {
        RoomMemory room = memory!;
        if (distance < Closest) Closest = distance;
        Dictionary<long, Visit> archive = exploration!.Cells;
        bool novel = !archive.TryGetValue(cell, out Visit? visit);
        if (path.Count > 0 && path.Count < 240) {
            if (novel || path.Count < visit!.Path.Length)
                archive[cell] = new Visit(path.ToArray(), distance, height, 1);
            else if (visit != null) archive[cell] = visit with { Seen = visit.Seen + 1 };
            if (archive.Count > ArchiveLimit + 32) TrimArchive(archive, ArchiveLimit);
        }

        float Reward(float oldDistance) => Math.Clamp((oldDistance - distance) / 24, -0.8f, 0.8f) +
            (novel ? .12f : -.06f) - (timed ? .04f : 0);
        Span<float> values = stackalloc float[Actions.Length];
        float transfer = .15f + (.65f * 8 / (8 + room.Attempts));
        float maximum = -1000;
        for (int action = 0; action < Actions.Length; action++) {
            if (float.IsNegativeInfinity(prior[action]) || !canDash && Actions[action].HasFlag(Move.Dash)) {
                values[action] = -1000;
                continue;
            }
            float blockage = blockedActions.GetValueOrDefault((cell, action)) * 1.6f;
            values[action] = ActionValue(room.Weights, action, features) + transfer * ActionValue(skills.Weights, action, features) - blockage;
            maximum = Math.Max(maximum, values[action]);
        }
        if (lastDecision != null) {
            float existing = ActionValue(room.Weights, lastDecision.Action, lastDecision.Features) +
                transfer * ActionValue(skills.Weights, lastDecision.Action, lastDecision.Features);
            float error = Reward(lastDistance) + .85f * maximum - existing;
            UpdateValue(lastDecision, Math.Clamp(error, -6, 6) * .19f);
        }

        int chosen;
        if (path.Count < prefix.Length && values[prefix[path.Count]] > -1000) chosen = prefix[path.Count];
        else {
            prefix = [];
            ReplaySteps = 0;
            // Sample the advanced moves as a group so eight related actions do not dominate exploration.
            bool tryTechnique = (timed ? random.NextDouble() < .06 : random.NextDouble() < .04);
            // Gumbel exploration keeps every legal action available as the readout improves.
            double best = double.NegativeInfinity;
            chosen = 0;
            double temperature = (random.NextDouble() < .22) ? 1.45 : .70;
            for (int action = 0; action < Actions.Length; action++) {
                if (values[action] <= -1000) continue;
                if (action >= OriginalActionCount && !tryTechnique && prior[action] < 100) continue;
                double noise = -Math.Log(-Math.Log(Math.Max(1e-12, random.NextDouble())));
                double score = Math.Clamp(values[action], -7, 2) + prior[action] + noise * temperature;
                if (score <= best) continue;
                chosen = action;
                best = score;
            }
        }
        lastDecision = new Decision(features, chosen);
        lastCell = cell;
        if (trace.Count == TraceLength) trace.Dequeue();
        trace.Enqueue(lastDecision);
        lastDistance = distance;
        path.Add((byte)chosen);
        return Actions[chosen];
    }

    internal bool End(AttemptResult result, string spawn, int elapsedFrames = 0, float? timeBonus = null) {
        if (memory == null) return false;
        LastResult = result;
        LastReward = result switch {
            AttemptResult.Clear => RoomClearPoints / 12.5f + (timeBonus ?? (timed && elapsedFrames > 0 ? TimeBonus(elapsedFrames) : 0)),
            AttemptResult.Death => -DeathPoints / 12.5f,
            AttemptResult.WrongExit or AttemptResult.Timeout => -1,
            _ => 0
        };
        LastCreditCount = 0;
        if (LastReward != 0) {
            float signal = LastReward * .22f;
            foreach (Decision decision in trace.Reverse()) {
                UpdateValue(decision, signal, transferRate: .24f);
                LastCreditCount++;
                signal *= .88f;
            }
        }
        if (result == AttemptResult.Clear) {
            Wins++;
            progress.RoomsCleared++;
            exploration!.RouteFailures = 0;
            if (timed && elapsedFrames > 0) {
                if (!memory.Times.TryGetValue(spawn, out RoomTimes? times)) memory.Times[spawn] = times = new RoomTimes();
                times.LastFrames = elapsedFrames;
                if (times.BestFrames == 0 || elapsedFrames < times.BestFrames) {
                    times.BestFrames = elapsedFrames;
                    if (path.Count > 0) memory.Routes[spawn] = path.ToArray();
                }
            } else if (!timed && path.Count > 0 &&
                       (!memory.Routes.TryGetValue(spawn, out byte[]? old) || path.Count <= old.Length || !knownRoute)) {
                memory.Routes[spawn] = path.ToArray();
            }
        } else if (result != AttemptResult.Interrupted) {
            if (result == AttemptResult.Death) {
                Deaths++;
                progress.Deaths++;
            }
            if (knownRoute) exploration!.RouteFailures++;
            DiscardDeadEnd();
        }
        lastDecision = null;
        trace.Clear();
        memory = null;
        return true;
    }

    private void DiscardDeadEnd() {
        Dictionary<long, Visit> archive = exploration!.Cells;
        int first = Math.Max(1, path.Count - 6);
        foreach (long cell in archive.Where(entry => entry.Value.Path.Length >= first &&
             entry.Value.Path.Length <= path.Count && entry.Value.Path.SequenceEqual(path.Take(entry.Value.Path.Length)))
             .Select(entry => entry.Key).ToArray())
            archive.Remove(cell);
    }

    private static float VisitPriority(Visit visit) => visit.Distance - visit.Height * .10f + Math.Min(visit.Seen, 100) * .45f;

    private static void TrimArchive(Dictionary<long, Visit> archive, int limit) {
        if (archive.Count <= limit) return;
        foreach (long cell in archive.OrderByDescending(pair => VisitPriority(pair.Value)).Take(archive.Count - limit)
                     .Select(pair => pair.Key).ToArray())
            archive.Remove(cell);
    }

    private static float ActionValue(float[] weights, int action, float[] features) {
        float value = 0;
        int offset = action * features.Length;
        for (int i = 0; i < features.Length; i++) value += weights[offset + i] * features[i];
        return Math.Clamp(value, -5, 5);
    }

    private void UpdateValue(Decision decision, float amount, float transferRate = .08f) {
        float[] features = decision.Features;
        float[] weights = memory!.Weights;
        float norm = 1;
        for (int i = 0; i < features.Length; i++) norm += features[i] * features[i];
        float step = amount / norm;
        int offset = decision.Action * features.Length;
        for (int i = 0; i < features.Length; i++) {
            float change = features[i] * step;
            weights[offset + i] = Math.Clamp(weights[offset + i] + change, -10, 10);
            skills.Weights[offset + i] = Math.Clamp(skills.Weights[offset + i] + change * transferRate, -4, 4);
        }
        Updates++;
        if (transferRate != 0) skills.Updates++;
    }

    internal void Save(string file) => WriteProgress(file, progress);

    internal static void WriteProgress<T>(string file, T progress) {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temporary = file + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(progress));
        File.Move(temporary, file, true);
    }
}
