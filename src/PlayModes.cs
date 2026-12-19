using System.Text.Json;
using System.Xml.Serialization;
using Celeste;
using Microsoft.Xna.Framework;

namespace FlyCeleste;

internal sealed class RoomPractice {
    private static readonly XmlSerializer SessionSerializer = new(typeof(Session));
    private readonly byte[] initialSession;
    private readonly Vector2 checkpoint;
    internal AreaKey Area { get; }
    internal string Name { get; }
    internal string SpawnKey { get; }
    internal string? Exit { get; set; }
    internal int Frames { get; set; }
    internal AttemptResult? Result { get; set; }

    internal RoomPractice(Level level, Player player) {
        Session session = level.Session;
        Area = session.Area;
        Name = session.Level;
        checkpoint = level.GetSpawnPoint(session.RespawnPoint ?? player.Position);
        SpawnKey = FormattableString.Invariant($"{checkpoint.X:R},{checkpoint.Y:R}");
        initialSession = UserIO.Serialize(session);
    }

    internal string ProgressFile(string root) => Path.Combine(root, "rooms",
        $"room-{Uri.EscapeDataString(Area.SID)}-{Area.Mode}-{Uri.EscapeDataString(Name)}.json");

    internal Session RestartSession() {
        using var stream = new MemoryStream(initialSession, writable: false);
        var session = (Session)SessionSerializer.Deserialize(stream)!;
        session.RespawnPoint = checkpoint;
        Frames = 0;
        Result = null;
        return session;
    }

    internal LevelLoader NewAttempt() => new(RestartSession(), checkpoint);
}

internal sealed class ChapterPractice(AreaKey area) {
    internal AreaKey Area { get; } = area;
    internal int Frames { get; set; }
    internal int SegmentStart { get; set; }
    internal int SegmentFrames => Math.Max(1, Frames - SegmentStart);
    internal long StartingScore { get; private set; }
    internal int StartingDeaths { get; private set; }
    internal string? ExploreRoom { get; private set; }

    internal string ProgressFile(string root) => Path.Combine(root, "chapters",
        $"chapter-{Uri.EscapeDataString(Area.SID)}-{Area.Mode}.json");

    internal LevelLoader NewAttempt(Training learner) {
        Frames = SegmentStart = 0;
        StartingScore = learner.Score;
        StartingDeaths = learner.Deaths;
        string[] knownRooms = learner.Rooms.Where(room => room.Value.Routes.Count > 0).Select(room => room.Key).ToArray();
        // Explore one previously solved room per run and use learned routes in the others.
        ExploreRoom = knownRooms.Length == 0 ? null : knownRooms[learner.ChapterAttempts % knownRooms.Length];
        learner.BeginChapterAttempt();
        return new LevelLoader(new Session(Area));
    }
}

internal sealed class CampaignProgress {
    internal const int LastChapter = 10;
    public int NextChapter { get; set; }
    public byte[]? Profile { get; set; }

    internal static CampaignProgress Load(string file) {
        var saved = File.Exists(file) ? JsonSerializer.Deserialize<CampaignProgress>(File.ReadAllText(file)) : null;
        return saved is { NextChapter: >= 0 and <= LastChapter } ? saved : new CampaignProgress();
    }

    internal void LoadProfile() {
        if (Profile == null) {
            SaveData.InitializeDebugMode(false);
            SaveData.Instance.Name = "FlyCeleste";
            return;
        }
        using var stream = new MemoryStream(Profile, writable: false);
        var restored = (SaveData)new XmlSerializer(typeof(SaveData)).Deserialize(stream)!;
        restored.DebugMode = true;
        SaveData.Start(restored, -1);
    }

    internal void Save(string file) {
        Profile = UserIO.Serialize(SaveData.Instance);
        Training.WriteProgress(file, this);
    }
}
