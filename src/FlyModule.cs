using Celeste;
using Celeste.Mod;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Monocle;
using Game = Celeste.Celeste;
using GameInput = Celeste.Input;

namespace FlyCeleste;

public sealed class FlyModule : EverestModule {
    private static readonly int[] Speeds = [1, 2, 4, 8, 16];
    private static readonly Keys[] MotorKeys = [Keys.NumPad1, Keys.NumPad2, Keys.NumPad3, Keys.NumPad4,
        Keys.NumPad5, Keys.NumPad6, Keys.NumPad7];
    private static readonly Binding[] MotorBindings = MotorKeys.Select(key => {
        var binding = new Binding();
        binding.Keyboard.Add(key);
        return binding;
    }).ToArray();
    private static readonly Binding Empty = new();
    private static readonly GameTime FixedTime = new(TimeSpan.Zero, TimeSpan.FromTicks(166667));
    private readonly float[] sensors = new float[FlyNetwork.Sensors];
    private readonly float[] prior = new float[Training.Actions.Length];
    private readonly int[] spikeHistory = new int[72];
    private readonly SpeedMoves speedMoves = new();
    private readonly PlatformVision platforms = new();
    private SpringTarget? springTarget;
    private int springBounces;
    private readonly HashSet<string> visited = new(StringComparer.Ordinal);
    private readonly KeyboardState[] motorStates = Enumerable.Range(0, 128)
        .Select(mask => new KeyboardState(MotorKeys.Where((_, i) => (mask & (1 << i)) != 0).ToArray())).ToArray();
    private FlyNetwork? brain;
    private Training? training;
    private SharedSkills? sharedSkills;
    private RoomPractice? practice;
    private ChapterPractice? chapterPractice;
    private (SaveData Profile, Session Session)? practiceReturn;
    private CampaignProgress? campaign;
    private string savePath = "", spawn = "", room = "";
    private string? testRoom;
    private int area = -1, multiplier = 1, remaining, frames, testFrames;
    private AreaMode areaMode;
    private int volume = 100;
    private int spikeIndex, spikeSamples;
    private int nextTechniqueFrame;
    private long nextAutosave;
    private int lastSavedUpdates, lastSavedAttempts, testSaveAfter;
    private bool saveFailed;
    private float baseMusic, baseSound;
    private bool audioAdjusted;
    private Action? restoreMotorInput;
    private Level? currentLevel;
    private Level? departingLevel;
    private Level? noDeathWipe;
    private Player? episodePlayer;
    private RoomNavigation? navigation;
    private Vector2 decisionPosition;
    private float bestDistance, testFurthestX;
    private int progressFrame, recoverUntil, replans, testHandoffAfter;
    private Vector2 goal;
    private Rectangle bounds;
    private Move move, previousMove;
    private KeyboardState previousKeys;
    private bool loaded, complete, reset, testMode;
    private bool stopAfterRoomLoad, testWaitForReturn, testCampaignHandoff;
    private bool testChapterLoop;
    private int testChapterClears;
    private Technique? testTechnique;
    private bool testBoostVerified, forcingRetry, techniquesEnabled = true;
    private static string ProgressRoot => Path.Combine(Everest.PathGame, "Saves", "FlyCeleste");
    private static string CampaignFile => Path.Combine(ProgressRoot, "campaign.json");
    private static string SkillsFile => Path.Combine(ProgressRoot, "skills.json");

    public override void Load() {
        On.Celeste.Celeste.Update += Update;
        On.Monocle.MInput.UpdateVirtualInputs += InputUpdate;
        On.Celeste.Level.Update += LevelUpdate;
        On.Celeste.Level.CompleteArea_bool_bool_bool += Complete;
        On.Celeste.Player.Die += PlayerDie;
        On.Celeste.Spring.OnCollide += SpringCollide;
        On.Celeste.PlayerDeadBody.End += DeathBodyEnd;
        On.Celeste.Level.DoScreenWipe += DeathScreenWipe;
        On.Celeste.Player.SuperJump += SuperJump;
        On.Celeste.Player.SuperWallJump += SuperWallJump;
        Everest.Events.Level.OnTransitionTo += RoomTransition;
        Everest.Events.Level.OnExit += OnLevelExit;
        Everest.Events.Celeste.OnExiting += SaveOnExit;
    }

    public override void Unload() {
        Stop("unloaded", returnToGame: false);
        On.Celeste.Celeste.Update -= Update;
        On.Monocle.MInput.UpdateVirtualInputs -= InputUpdate;
        On.Celeste.Level.Update -= LevelUpdate;
        On.Celeste.Level.CompleteArea_bool_bool_bool -= Complete;
        On.Celeste.Player.Die -= PlayerDie;
        On.Celeste.Spring.OnCollide -= SpringCollide;
        On.Celeste.PlayerDeadBody.End -= DeathBodyEnd;
        On.Celeste.Level.DoScreenWipe -= DeathScreenWipe;
        On.Celeste.Player.SuperJump -= SuperJump;
        On.Celeste.Player.SuperWallJump -= SuperWallJump;
        Everest.Events.Level.OnTransitionTo -= RoomTransition;
        Everest.Events.Level.OnExit -= OnLevelExit;
        Everest.Events.Celeste.OnExiting -= SaveOnExit;
    }

    private void LevelUpdate(On.Celeste.Level.orig_Update orig, Level level) {
        if (level != departingLevel) orig(level);
    }

    private void Update(On.Celeste.Celeste.orig_Update orig, Game self, GameTime time) {
        KeyboardState keys = Keyboard.GetState();
        bool Pressed(Keys key) => keys.IsKeyDown(key) && !previousKeys.IsKeyDown(key);
        bool control = keys.IsKeyDown(Keys.LeftControl) || keys.IsKeyDown(Keys.RightControl);
        bool shift = keys.IsKeyDown(Keys.LeftShift) || keys.IsKeyDown(Keys.RightShift);
        if (Pressed(Keys.F10) || stopAfterRoomLoad && Engine.Scene is Level) {
            if ((practice != null || chapterPractice != null) && Engine.Scene is LevelLoader) stopAfterRoomLoad = true;
            else Stop("stopped");
        }
        if (Engine.Scene is Level level && departingLevel == null) {
            if (Pressed(Keys.F12) && shift && chapterPractice == null && !level.Transitioning && !level.InCutscene && !UserIO.Saving)
                StartChapterPractice(level.Session.Area, level);
            else if (practice == null && ((Pressed(Keys.F12) && !shift) || testRoom == level.Session.Level)) {
                if (StartPractice(level)) testRoom = null;
            }
        }
        if (training != null) {
            if (control && Pressed(Keys.T)) {
                techniquesEnabled = !techniquesEnabled;
                if (!techniquesEnabled) speedMoves.Reset();
            }
            int speedIndex = Math.Max(0, Array.IndexOf(Speeds, multiplier));
            if (Pressed(Keys.F11)) multiplier = multiplier == 1 ? 8 : 1;
            if (Pressed(Keys.OemOpenBrackets)) multiplier = Speeds[Math.Max(0, speedIndex - 1)];
            if (Pressed(Keys.OemCloseBrackets)) multiplier = Speeds[Math.Min(Speeds.Length - 1, speedIndex + 1)];
            if (Pressed(Keys.OemMinus) || Pressed(Keys.Subtract)) SetVolume(volume - 10);
            if (Pressed(Keys.OemPlus) || Pressed(Keys.Add)) SetVolume(volume + 10);
            if (Pressed(Keys.M)) SetVolume(volume == 0 ? 100 : 0);
        }
        if (Engine.Scene is Overworld && training == null) {
            if (Pressed(Keys.F8)) {
                if (control) StartCampaign();
                else StartChapterPractice(new AreaKey(0));
            }
            else if (Pressed(Keys.F9)) StartChapterPractice(new AreaKey(1));
            else if (Pressed(Keys.F7)) StartChapterPractice(new AreaKey(2));
            else if (!loaded) {
                loaded = true;
                if (int.TryParse(Environment.GetEnvironmentVariable("FLYCELESTE_TEST_CHAPTER"), out int chapter) && chapter is >= 0 and <= 2) {
                    testMode = true;
                    multiplier = 24;
                    testRoom = Environment.GetEnvironmentVariable("FLYCELESTE_TEST_ROOM");
                    testCampaignHandoff = Environment.GetEnvironmentVariable("FLYCELESTE_TEST_CAMPAIGN") == "1";
                    testChapterLoop = Environment.GetEnvironmentVariable("FLYCELESTE_TEST_CHAPTER_LOOP") == "1";
                    int.TryParse(Environment.GetEnvironmentVariable("FLYCELESTE_TEST_SAVE_AFTER"), out testSaveAfter);
                    int.TryParse(Environment.GetEnvironmentVariable("FLYCELESTE_TEST_PROGRESS_AFTER"), out testHandoffAfter);
                    Enum.TryParse(Environment.GetEnvironmentVariable("FLYCELESTE_TEST_SIDE"), out AreaMode testSide);
                    if (Enum.TryParse(Environment.GetEnvironmentVariable("FLYCELESTE_TEST_TECH"), true, out Technique technique))
                        testTechnique = technique;
                    if (testCampaignHandoff) StartCampaign();
                    else if (testChapterLoop) StartChapterPractice(new AreaKey(chapter, testSide));
                    else Start(chapter);
                }
            }
        }
        previousKeys = keys;
        int speed = training != null && Engine.Scene is Level { Paused: false } ? multiplier : 1;
        for (int i = 0; i < speed; i++) {
            try { orig(self, training != null ? FixedTime : time); }
            finally {
                restoreMotorInput?.Invoke();
                restoreMotorInput = null;
            }
            if (departingLevel != null && Engine.Scene != departingLevel) departingLevel = null;
            if (testSaveAfter > 0 && training?.Updates >= testSaveAfter) {
                self.Exit();
                break;
            }
            if (testHandoffAfter > 0 && (training is { Wins: > 0 } || testFrames >= testHandoffAfter)) {
                Log($"Movement test: {training?.Wins} exits, {training?.Deaths} deaths, {replans} replans, furthest X {testFurthestX:F1}.");
                Stop("movement test completed");
                self.Exit();
                break;
            }
            if (testBoostVerified) {
                Stop("speed technique test completed");
                self.Exit();
                break;
            }
            if (practice is { Result: AttemptResult result } run) {
                FinishPractice(run, result);
                if (testMode && training is { Wins: >= 5 }) {
                    Stop("room practice test completed");
                    testWaitForReturn = true;
                } else if (result == AttemptResult.Death && Engine.Scene is Level deadRoom && deadRoom.Session.Level == run.Name) {
                    deadRoom.Session = run.RestartSession();
                    WithoutDeathWipe(deadRoom, deadRoom.Reload);
                } else QueueLevel(run.NewAttempt());
                break;
            }
            if (complete) {
                if (testChapterLoop && ++testChapterClears >= 2) {
                    Stop("chapter loop test completed");
                    self.Exit();
                    break;
                }
                FinishChapter();
                if (testMode && !testCampaignHandoff && !testChapterLoop) self.Exit();
                break;
            }
            if (testWaitForReturn && departingLevel == null && Engine.Scene is Level) {
                Log($"Room practice returned to save slot {SaveData.Instance.FileSlot} in {((Level)Engine.Scene).Session.Level}.");
                self.Exit();
                break;
            }
            if (testCampaignHandoff && campaign is { NextChapter: > 0 } && Engine.Scene is Level next &&
                next.Session.Area.ID == campaign.NextChapter && training?.Active == true) {
                Stop("campaign handoff test completed");
                self.Exit();
                break;
            }
            if (testMode && ++testFrames > 220000) {
                Stop("test frame limit");
                self.Exit();
                break;
            }
            if (training == null || Engine.Scene is not Level) break;
        }
        if (training is { } learner && Stopwatch.GetTimestamp() >= nextAutosave &&
            (saveFailed || learner.Updates != lastSavedUpdates || learner.TotalAttempts != lastSavedAttempts)) Save();
    }

    private void Prepare(AreaKey key, string file, bool timed = false, string? seedFile = null) {
        if (brain == null) {
            if (!Everest.Content.TryGet("FlyCeleste/brain", out ModAsset asset) &&
                !Everest.Content.TryGet("FlyCeleste/brain.bin", out asset))
                throw new FileNotFoundException("FlyWire graph is missing from the mod.");
            brain = new FlyNetwork(asset.Stream);
        }
        sharedSkills ??= SharedSkills.Load(SkillsFile);
        training = new Training(file, testMode ? 783 + key.ID : Environment.TickCount, timed, seedFile, sharedSkills);
        savePath = file;
        Log($"Loaded {key.SID} ({key.Mode}): {training.TotalAttempts} previous attempts, {training.RestoredRoutes} completed routes, {training.RestoredCells} exploration positions, {training.SharedUpdates} shared updates.");
        if (!audioAdjusted) {
            baseMusic = Audio.MusicVolume;
            baseSound = Audio.SfxVolume;
            SetVolume(volume);
        }
        area = key.ID;
        areaMode = key.Mode;
        ResetPlayState();
    }

    private void ResetPlayState() {
        visited.Clear();
        currentLevel = null;
        episodePlayer = null;
        navigation = null;
        spawn = room = "";
        move = previousMove = Move.None;
        speedMoves.Reset(all: true);
        platforms.Reset(all: true);
        springTarget = null;
        springBounces = 0;
        frames = spikeIndex = spikeSamples = nextTechniqueFrame = 0;
        reset = complete = stopAfterRoomLoad = false;
    }

    private void SwitchPractice(Level? source, string reason) {
        var saved = practiceReturn ?? (source == null ? null : (SaveData.Instance, source.Session));
        Stop(reason, returnToGame: false);
        practiceReturn = saved;
    }

    private void StartChapterPractice(AreaKey key, Level? source = null) {
        try {
            SwitchPractice(source, "switching to chapter practice");
            var run = new ChapterPractice(key);
            chapterPractice = run;
            string? seedFile = key.Mode == AreaMode.Normal && key.SID.StartsWith("Celeste/", StringComparison.Ordinal)
                ? Path.Combine(ProgressRoot, $"chapter-{key.ID}.json") : null;
            Prepare(key, run.ProgressFile(ProgressRoot), timed: true, seedFile: seedFile);
            SaveData.InitializeDebugMode(false);
            SaveData.Instance.Name = "FlyCeleste";
            SaveData.Instance.CheatMode = key.ID is 9 or 10 && key.SID.StartsWith("Celeste/", StringComparison.Ordinal);
            RepeatChapter(run);
            Log($"Practicing the full chapter {key.SID} ({key.Mode}).");
        } catch (Exception error) {
            Stop("chapter practice startup error");
            Log(error.ToString());
        }
    }

    private void RepeatChapter(ChapterPractice run) {
        ResetPlayState();
        QueueLevel(run.NewAttempt(training!));
        Save();
        Log($"Chapter {run.Area.SID} practice run {training!.ChapterAttempts} started from the beginning.");
    }

    private void Start(int chapter, bool keepProfile = false) {
        try {
            var key = new AreaKey(chapter, AreaMode.Normal);
            Prepare(key, Path.Combine(ProgressRoot, $"chapter-{chapter}.json"));
            if (!keepProfile) {
                SaveData.InitializeDebugMode(false);
                SaveData.Instance.Name = "FlyCeleste";
            }
            // The two bonus chapters use heart-count doors. Unlock those in the campaign's
            // temporary profile so a run can continue even if it did not collect optional hearts.
            if (campaign != null) SaveData.Instance.CheatMode = chapter >= 9;
            QueueLevel(new LevelLoader(new Session(key)));
            Save();
            Log($"Started chapter {chapter}, {brain!.Neurons} FlyWire neurons, {brain.Connections} connections, {training!.Rooms.Count} learned rooms.");
        } catch (Exception error) {
            Stop("startup error");
            Log(error.ToString());
        }
    }

    private void StartCampaign() {
        try {
            campaign = CampaignProgress.Load(CampaignFile);
            campaign.LoadProfile();
            Log($"Campaign starting at chapter {campaign.NextChapter} of {CampaignProgress.LastChapter}.");
            Start(campaign.NextChapter, keepProfile: true);
        } catch (Exception error) {
            Stop("campaign startup error");
            Log(error.ToString());
        }
    }

    private bool StartPractice(Level level) {
        Player? player = level.Tracker.GetEntity<Player>();
        if (player == null || player.Dead || level.Transitioning || level.InCutscene || UserIO.Saving ||
            level.Session.LevelData.Spawns.Count == 0 || player.StateMachine.State is Player.StIntroWalk or Player.StIntroJump or Player.StIntroRespawn or Player.StIntroWakeUp)
            return false;
        try {
            var run = new RoomPractice(level, player);
            SwitchPractice(level, "switching to room practice");
            practice = run;
            Prepare(run.Area, run.ProgressFile(ProgressRoot), timed: true);
            SaveData.InitializeDebugMode(false);
            SaveData.Instance.Name = "FlyCeleste";
            QueueLevel(run.NewAttempt());
            Save();
            Log($"Practicing {run.Area.SID}/{run.Name} from {run.SpawnKey}.");
            return true;
        } catch (Exception error) {
            Stop("room startup error");
            Log(error.ToString());
            return false;
        }
    }

    private void QueueLevel(LevelLoader loader) {
        departingLevel = Engine.Scene as Level;
        Engine.Scene = loader;
    }

    private void Stop(string reason, bool returnToGame = true) {
        if (training != null) {
            Save();
            Log($"{reason}; chapter {area}; {visited.Count} rooms visited; {training.Attempts} attempts; {training.Wins} exits reached; {training.Updates} learning updates.");
        }
        var saved = practiceReturn;
        practiceReturn = null;
        practice = null;
        chapterPractice = null;
        campaign = null;
        training = null;
        currentLevel = null;
        episodePlayer = null;
        complete = reset = stopAfterRoomLoad = false;
        move = previousMove = Move.None;
        speedMoves.Reset();
        if (audioAdjusted) {
            Audio.MusicVolume = baseMusic;
            Audio.SfxVolume = baseSound;
            audioAdjusted = false;
        }
        if (saved is { } original && returnToGame) {
            SaveData.Instance = original.Profile;
            QueueLevel(new LevelLoader(original.Session));
        }
    }

    private void SetVolume(int percent) {
        volume = Math.Clamp(percent, 0, 100);
        Audio.MusicVolume = baseMusic * volume / 100f;
        Audio.SfxVolume = baseSound * volume / 100f;
        audioAdjusted = true;
    }

    private static void Log(string message) => Logger.Log(LogLevel.Info, "FlyCeleste", message);

    private void SaveOnExit() {
        if (training is not { } learner) return;
        Save();
        if (!saveFailed) Log($"Saved training on game exit: {learner.TotalAttempts} attempts and {learner.SharedUpdates} shared updates.");
    }

    private void Save() {
        if (training is not { } learner) return;
        nextAutosave = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 8;
        saveFailed = false;
        try {
            learner.Save(savePath);
            Training.WriteProgress(SkillsFile, sharedSkills!);
            lastSavedAttempts = learner.TotalAttempts;
            lastSavedUpdates = learner.Updates;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            saveFailed = true;
            Log($"Could not save training: {error.Message}");
        }
    }

    private ScreenWipe Complete(On.Celeste.Level.orig_CompleteArea_bool_bool_bool orig, Level level,
                                bool spotlight, bool noWipe, bool noRegister) {
        ScreenWipe wipe = orig(level, spotlight, noWipe, noRegister);
        RegisterCompletion(level);
        return wipe;
    }

    private void OnLevelExit(Level level, LevelExit exit, LevelExit.Mode mode, Session session, HiresSnow snow) {
        if (mode is LevelExit.Mode.Completed or LevelExit.Mode.CompletedInterlude) RegisterCompletion(level);
        else if (mode is LevelExit.Mode.GiveUp or LevelExit.Mode.SaveAndQuit && Controls(level)) Stop("left training", returnToGame: false);
    }

    private bool Controls(Level level) => training != null && level != departingLevel &&
        level.Session.Area.ID == area && level.Session.Area.Mode == areaMode;

    private PlayerDeadBody? PlayerDie(On.Celeste.Player.orig_Die orig, Player player,
                                      Vector2 direction, bool evenIfInvincible, bool registerDeath) {
        bool scoreDeath = !forcingRetry && player.Scene is Level level && Controls(level) && player == episodePlayer;
        PlayerDeadBody? body = orig(player, direction, evenIfInvincible, registerDeath);
        if (scoreDeath && body != null && training is { } learner && EndAttempt(AttemptResult.Death)) {
            if (practice is { } run) run.Result ??= AttemptResult.Death;
            else if (learner.Deaths % 12 == 0) Save();
        }
        return body;
    }

    private void DeathBodyEnd(On.Celeste.PlayerDeadBody.orig_End orig, PlayerDeadBody body) {
        if (body.Scene is Level level && Controls(level)) WithoutDeathWipe(level, () => orig(body));
        else orig(body);
    }

    private void SpringCollide(On.Celeste.Spring.orig_OnCollide orig, Spring spring, Player player) {
        Vector2 before = player.Speed;
        orig(spring, player);
        if (player.Scene is not Level level || !Controls(level) || player.Speed == before) return;
        Vector2 launch = SpringVision.LaunchDirection(spring.Orientation);
        if (launch.X == 0 ? launch.Y < 0 && player.Speed.Y <= -180 : launch.X * player.Speed.X >= 235)
            springBounces++;
    }

    private void DeathScreenWipe(On.Celeste.Level.orig_DoScreenWipe orig, Level level, bool wipeIn, Action? after, bool hiresSnow) {
        if (level != noDeathWipe) {
            orig(level, wipeIn, after, hiresSnow);
            return;
        }
        // Run the normal death callback after the entity update, then suppress its respawn wipe as well.
        if (after != null) level.OnEndOfFrame += () => WithoutDeathWipe(level, after);
    }

    private void WithoutDeathWipe(Level level, Action action) {
        Level? previous = noDeathWipe;
        noDeathWipe = level;
        try { action(); }
        finally { noDeathWipe = previous; }
    }

    private bool EndAttempt(AttemptResult result, int elapsedFrames = 0, float? timeBonus = null) {
        Training learner = training!;
        if (!learner.End(result, spawn, elapsedFrames, timeBonus)) return false;
        if (result == AttemptResult.Clear || result == AttemptResult.Death && (learner.Deaths <= 3 || learner.Deaths % 25 == 0)) {
            string points = result == AttemptResult.Clear ? $"+{Training.RoomClearPoints}" : $"-{Training.DeathPoints}";
            Log($"Room {room}: {result}, {points} points, score {learner.Score}, reward {learner.LastReward:F3}, decisions updated {learner.LastCreditCount}.");
        }
        return true;
    }

    private void SuperJump(On.Celeste.Player.orig_SuperJump orig, Player player) {
        orig(player);
        if (speedMoves.Active && speedMoves.Current != Technique.Wallbounce) RegisterBoost(player);
    }

    private void SuperWallJump(On.Celeste.Player.orig_SuperWallJump orig, Player player, int direction) {
        orig(player, direction);
        if (speedMoves.Active && speedMoves.Current == Technique.Wallbounce) RegisterBoost(player);
    }

    private void RegisterBoost(Player player) {
        if (player.Scene is not Level level || !Controls(level)) return;
        speedMoves.RegisterBoost();
        if (testTechnique == speedMoves.Current) {
            Log($"Verified {speedMoves.Current} via native boost; speed {player.Speed}; dash stock {player.Dashes}.");
            testBoostVerified = true;
        }
    }

    private void RegisterCompletion(Level level) {
        if (!Controls(level) || complete) return;
        if (practice is { } run) {
            if (run.Frames > 0) run.Result ??= AttemptResult.Clear;
        } else if (chapterPractice is { } chapterRun) {
            int elapsed = Math.Max(1, chapterRun.Frames);
            EndAttempt(AttemptResult.Clear, chapterRun.SegmentFrames, Training.TimeBonus(elapsed, referenceFrames: 3600));
            training!.CompleteChapterAttempt(elapsed);
            long points = training.Score - chapterRun.StartingScore;
            int deaths = training.Deaths - chapterRun.StartingDeaths;
            Log($"Chapter practice clear in {elapsed} frames; best {training.ChapterTime.BestFrames}; score {points}; deaths {deaths}.");
            complete = true;
        } else {
            EndAttempt(AttemptResult.Clear);
            training!.CompleteRun();
            complete = true;
        }
    }

    private void RoomTransition(Level level, LevelData next, Vector2 direction) {
        if (practice is { Frames: > 0 } run && Controls(level) && room == run.Name)
            run.Result ??= run.Exit == null || run.Exit == next.Name ? AttemptResult.Clear : AttemptResult.WrongExit;
    }

    private void FinishPractice(RoomPractice run, AttemptResult result) {
        Training learner = training!;
        if (result != AttemptResult.Death) EndAttempt(result, run.Frames);
        if (result == AttemptResult.Clear) {
            learner.CompleteRun();
            RoomTimes? times = learner.GetTimes(run.Name, run.SpawnKey);
            Log($"Room {run.Name} cleared in {run.Frames} frames; best {times?.BestFrames}; clears {learner.Wins}.");
            Save();
        } else if (learner.Attempts % 12 == 0) Save();
        episodePlayer = null;
        room = "";
        move = previousMove = Move.None;
        reset = false;
    }

    private void FinishChapter() {
        if (chapterPractice is { } run) {
            RepeatChapter(run);
            return;
        }
        if (campaign == null) {
            Stop("chapter completed");
            return;
        }
        Save();
        campaign.NextChapter = area + 1;
        try { campaign.Save(CampaignFile); }
        catch (IOException error) { Stop($"could not save campaign: {error.Message}"); return; }
        catch (UnauthorizedAccessException error) { Stop($"could not save campaign: {error.Message}"); return; }
        if (campaign.NextChapter > CampaignProgress.LastChapter) {
            Stop("campaign completed");
            return;
        }
        Log($"Campaign chapter {area} completed. Starting chapter {campaign.NextChapter}.");
        Start(campaign.NextChapter, keepProfile: true);
    }

    private Move Think(Level level) {
        Training learner = training!;
        if (currentLevel != level) {
            currentLevel = level;
            level.Add(new StatusHud(this));
            level.Add(new ProgressMarkers(this));
        }
        frames++;
        Player? player = level.Tracker.GetEntity<Player>();
        string name = level.Session.Level;
        if (practice is { } run && (run.Result != null || name != run.Name)) {
            if (run.Frames > 0) run.Result ??= run.Exit == null || run.Exit == name ? AttemptResult.Clear : AttemptResult.WrongExit;
            return Move.None;
        }
        if (name != room) {
            bool forward = visited.Add(name);
            EndAttempt(forward ? AttemptResult.Clear : AttemptResult.WrongExit, chapterPractice?.SegmentFrames ?? 0);
            if (room.Length > 0) {
                Log($"Room {room} -> {name}; exits {learner.Wins}; updates {learner.Updates}.");
                Save();
            }
            episodePlayer = null;
            room = name;
            remaining = 0;
            move = Move.None;
            speedMoves.Reset();
            bounds = level.Bounds;
            goal = ExitGoal(level);
            navigation = null;
            platforms.Reset();
            springTarget = null;
        }
        if (player == null || player.Dead) {
            if (learner.Active) {
                AttemptResult result = player?.Dead == true ? AttemptResult.Death : AttemptResult.Interrupted;
                EndAttempt(result);
                if (practice != null) practice.Result = result;
                else if (learner.Attempts % 12 == 0) Save();
            }
            episodePlayer = null;
            speedMoves.Reset();
            platforms.Reset();
            return Move.None;
        }
        if (level.Transitioning) return Move.None;
        if (level.InCutscene) {
            speedMoves.Reset();
            if (frames % 20 != 0) return Move.None;
            // The prologue ends by waiting for its on-screen diagonal dash prompt.
            if (level.Entities.FindFirst<CS00_Ending>() != null) return Move.Up | Move.Right | Move.Dash;
            return Move.Jump;
        }
        int state = player.StateMachine.State;
        if (state is Player.StIntroWalk or Player.StIntroJump or Player.StIntroRespawn or Player.StIntroWakeUp)
            return Move.None;
        if (!learner.Active || player != episodePlayer) {
            episodePlayer = player;
            spawn = practice?.SpawnKey ?? $"{(int)player.X},{(int)player.Y}";
            learner.Begin(room, spawn, exploreKnown: chapterPractice == null || chapterPractice.ExploreRoom == room);
            if (learner.Attempts <= 3 && learner.ReplaySteps > 0)
                Log($"Room {room} resumes from {learner.ArchivedCells} explored positions with a prefix of {learner.ReplaySteps} decisions.");
            if (chapterPractice != null) chapterPractice.SegmentStart = chapterPractice.Frames;
            brain!.Reset();
            remaining = 0;
            move = Move.None;
            speedMoves.Reset();
            reset = false;
            progressFrame = frames;
            recoverUntil = 0;
            bestDistance = float.PositiveInfinity;
            decisionPosition = player.Position;
        }
        if (testHandoffAfter > 0) testFurthestX = Math.Max(testFurthestX, player.X - bounds.Left);
        Vector2 toExit = goal - player.BottomCenter;
        learner.RecordPosition(player.CenterX, player.Bottom, MathF.Abs(toExit.X) + .77f * MathF.Abs(toExit.Y));
        platforms.Sample(level, frames, Engine.DeltaTime);
        if (platforms.Steer(player, Engine.DeltaTime) is Move landingMove) return landingMove;
        if (speedMoves.Active) return speedMoves.Next();
        if (remaining-- > 0) return move;
        if (learner.Steps >= 310) {
            if (practice != null) practice.Result = AttemptResult.Timeout;
            else {
                EndAttempt(AttemptResult.Timeout);
                reset = true;
            }
            return Move.None;
        }
        Vector2 delta = goal - player.Position;
        float distance = MathF.Abs(delta.X) + MathF.Abs(delta.Y) * .77f;
        RoomNavigation? guide = navigation;
        if (guide == null && !learner.ClearedCurrentRoom && bounds.Width * (long)bounds.Height <= 2_000_000)
            navigation = guide = new RoomNavigation(player, bounds, goal);
        if (guide != null && guide.TrySteer(player.Position, out Vector2 local, out float routeDistance)) {
            distance = routeDistance;
            if (routeDistance > 24) delta = local;
        }
        if (distance + 8 < bestDistance) {
            bestDistance = distance;
            progressFrame = frames;
        } else if (frames - progressFrame >= 96) {
            learner.Replan();
            progressFrame = frames;
            recoverUntil = frames + 56;
            replans++;
        }
        Observe(player, delta, state);
        platforms.Observe(player, delta, sensors.AsSpan(FlyNetwork.TerrainSensors, FlyNetwork.PlatformSensors));
        springTarget = SpringVision.Observe(level, player, delta, sensors.AsSpan(FlyNetwork.TerrainSensors + FlyNetwork.PlatformSensors));
        bool movingIntoWall = (move.HasFlag(Move.Left) && sensors[6] > 0) || (move.HasFlag(Move.Right) && sensors[7] > 0);
        if (movingIntoWall && !move.HasFlag(Move.Grab) && MathF.Abs(player.X - decisionPosition.X) < 2) {
            learner.RegisterBlockedAction();
            recoverUntil = Math.Max(recoverUntil, frames + 20);
        }
        decisionPosition = player.Position;
        SetPrior(player, delta, frames < recoverUntil);
        float height = bounds.Bottom - player.Y;
        long cell = PackCell(player, state);
        float[] activity = brain!.Encode(sensors);
        spikeHistory[spikeIndex] = brain.Spikes;
        spikeIndex = (spikeIndex + 1) % spikeHistory.Length;
        spikeSamples = Math.Min(spikeHistory.Length, spikeSamples + 1);
        Move chosen = learner.Decide(activity, cell, distance, height, prior, player.Dashes > 0);
        if (platforms.Target is { Wait: 0 } plan && MatchesLanding(chosen, player, plan) && !previousMove.HasFlag(Move.Jump)) {
            platforms.Commit(plan);
            remaining = 0;
            move = Move.None;
            return chosen;
        }
        if (SpeedMoves.IsTechnique(chosen)) {
            nextTechniqueFrame = frames + 72;
            remaining = 0;
            move = Move.None;
            return speedMoves.Begin(chosen);
        }
        move = chosen;
        remaining = 7;
        if (frames % 1800 < 8)
            Log($"Learning {room}, p={player.X:F0},{player.Y:F0}, target={goal.X:F0},{goal.Y:F0}, attempts={learner.Attempts}, steps={learner.Steps}, updates={learner.Updates}, spikes={brain.Spikes}.");
        Move released = Move.None;
        if (sensors[5] > 0 || sensors[6] > 0 || sensors[7] > 0) released |= previousMove & Move.Jump;
        released |= previousMove & Move.Dash;
        return move & ~released;
    }

    private Vector2 ExitGoal(Level level) {
        Rectangle b = level.Bounds;
        Vector2 target = new(b.Right + 6, b.Bottom - 24);
        string? targetRoom = null;
        float best = float.PositiveInfinity;
        int order = level.Session.MapData.Levels.FindIndex(data => data.Name == room);
        for (int i = 0; i < level.Session.MapData.Levels.Count; i++) {
            LevelData next = level.Session.MapData.Levels[i];
            if (next.Name == room || next.Dummy || next.Spawns.Count == 0) continue;
            if (area == 0 && int.TryParse(room, out int prologue) && next.Name != (prologue + 1).ToString()) continue;
            if (area != 0 && visited.Contains(next.Name)) continue;
            Rectangle n = next.Bounds;
            int top = Math.Max(b.Top, n.Top), bottom = Math.Min(b.Bottom, n.Bottom);
            int left = Math.Max(b.Left, n.Left), right = Math.Min(b.Right, n.Right);
            Vector2 candidate;
            if (bottom > top && Math.Abs(n.Left - b.Right) <= 8) candidate = new(b.Right + 5, bottom - 12);
            else if (bottom > top && Math.Abs(n.Right - b.Left) <= 8) candidate = new(b.Left - 5, bottom - 12);
            else if (right > left && Math.Abs(n.Bottom - b.Top) <= 8) candidate = new((left + right) / 2, b.Top - 6);
            else if (right > left && Math.Abs(n.Top - b.Bottom) <= 8) candidate = new((left + right) / 2, b.Bottom + 6);
            else continue;
            float cost = NaturalRoomDifference(room, next.Name, i, order);
            if (cost >= best) continue;
            best = cost;
            targetRoom = next.Name;
            target = candidate;
            Vector2 nearest = next.Spawns.MinBy(point => Vector2.DistanceSquared(point, candidate));
            if (target.X < b.Left || target.X > b.Right) target.Y = Math.Clamp(nearest.Y, top, bottom);
            else target.X = Math.Clamp(nearest.X, left, right);
        }
        if (practice != null) practice.Exit = targetRoom;
        Log($"Target {room} {b}: {target}{(targetRoom == null ? "" : $" toward room {targetRoom}")}.");
        return target;
    }

    private static float NaturalRoomDifference(string from, string to, int targetIndex, int sourceIndex) {
        static int RoomNumber(string name) => int.TryParse(new string(name.TakeWhile(char.IsAsciiDigit).ToArray()), out int value) ? value : -1;
        int a = RoomNumber(from), b = RoomNumber(to);
        if (a < 0 || b < 0) return 15 + Math.Abs(targetIndex - sourceIndex);
        if (b == a + 1) return to.All(char.IsAsciiDigit) ? 0 : 1;
        if (a == b) return 2 + to.Length * .1f;
        return 5 + Math.Abs(b - a) + (b < a ? 5 : 0);
    }

    private void Observe(Player player, Vector2 delta, int state) {
        float Solid(float x, float y) => player.CollideCheck<Solid>(player.Position + new Vector2(x, y)) ? 1 : -1;
        float Support(float x, float y) {
            Vector2 sample = player.Position + new Vector2(x, y);
            return player.CollideCheck<Solid>(sample) || player.CollideCheck<JumpThru>(sample) ? 1 : -1;
        }
        float Danger(float x, float y) => player.CollideCheck<Spikes>(player.Position + new Vector2(x, y)) ? 1 : -1;
        sensors[0] = Math.Clamp(delta.X / 100, -1, 1);
        sensors[1] = Math.Clamp(delta.Y / 80, -1, 1);
        sensors[2] = Math.Clamp(player.Speed.X / 240, -1, 1);
        sensors[3] = Math.Clamp(player.Speed.Y / 200, -1, 1);
        sensors[4] = player.Dashes > 0 ? 1 : -1;
        sensors[5] = Support(0, 2);
        sensors[6] = Solid(-8, 0); sensors[7] = Solid(8, 0);
        sensors[8] = Support(-12, 8); sensors[9] = Support(12, 8);
        sensors[10] = Support(-24, 14); sensors[11] = Support(24, 14);
        sensors[12] = Solid(0, -16);
        sensors[13] = Danger(-12, 0); sensors[14] = Danger(12, 0);
        sensors[15] = Math.Clamp(player.Stamina / 55 - 1, -1, 1);
        sensors[16] = state == Player.StClimb ? 1 : -1;
        sensors[17] = Math.Clamp((bounds.Bottom - player.Y) / 50 - 1, -1, 1);
    }

    private void SetPrior(Player player, Vector2 delta, bool recovering) {
        bool right = delta.X >= 0;
        bool wall = sensors[right ? 7 : 6] > 0;
        bool obstacle = wall || sensors[right ? 14 : 13] > 0;
        bool gap = sensors[right ? 11 : 10] < 0;
        Move forward = right ? Move.Right : Move.Left;
        for (int i = 0; i < prior.Length; i++) {
            Move candidate = Training.Actions[i];
            if (SpeedMoves.IsTechnique(candidate)) {
                bool testing = testTechnique == SpeedMoves.Kind(candidate);
                bool available = (testing || techniquesEnabled && training!.ClearedCurrentRoom && !recovering && frames >= nextTechniqueFrame) &&
                    SpeedMoves.CanStart(candidate, player);
                prior[i] = !available ? float.NegativeInfinity
                    : testing ? 100 + (SpeedMoves.Direction(candidate) == forward ? 4 : 0)
                    : SpeedMoves.Direction(candidate) == forward ? -.6f : -1.45f;
                continue;
            }
            float value = 0;
            bool dash = candidate.HasFlag(Move.Dash);
            bool jump = candidate.HasFlag(Move.Jump);
            bool grab = candidate.HasFlag(Move.Grab);
            Vector2 heading = new Vector2((candidate.HasFlag(Move.Right) ? 1 : 0) - (candidate.HasFlag(Move.Left) ? 1 : 0),
                (candidate.HasFlag(Move.Down) ? 1 : 0) - (candidate.HasFlag(Move.Up) ? 1 : 0));
            if (dash && DashBlocked(player, heading)) {
                prior[i] = float.NegativeInfinity;
                continue;
            }
            if (candidate.HasFlag(forward)) value += .9f;
            if (candidate == forward && !obstacle && !gap && delta.Y > -12 && MathF.Abs(delta.X) >= 6)
                value += move == forward ? 3.4f : 2.25f;
            if (candidate.HasFlag(right ? Move.Left : Move.Right)) value -= .6f;
            if (jump) value += obstacle || (gap && sensors[5] > 0) ? .9f : .05f;
            if (grab) value += obstacle ? .70f : -.3f;
            if (candidate.HasFlag(Move.Up)) value += delta.Y < -12 ? .85f : -.24f;
            if (candidate.HasFlag(Move.Down)) value += delta.Y > 12 ? .35f : -.55f;
            if (dash) value += gap && sensors[3] > .25f ? .3f : -.65f;
            if (obstacle && candidate == forward) value -= 2.7f;
            if (wall && grab && candidate.HasFlag(forward) && delta.Y < -4) value += 1.9f;
            if (recovering && candidate == move && !grab) value -= 2.1f;
            if (recovering && obstacle && dash && heading.Y != 0 && (delta.Y < 0) == (heading.Y < 0)) value += .55f;
            if (recovering && jump && !candidate.HasFlag(forward) && obstacle) value += 1.3f;
            if (candidate == Move.None) value -= .36f;
            if (platforms.Target is { } plan) {
                if (plan.Wait == 0 && MatchesLanding(candidate, player, plan)) value += 3.4f;
                else if (plan.Wait > 0 && candidate == Move.None) value += 2.5f;
            }
            if (springTarget is { Useful: true } spring) {
                if (MathF.Abs(spring.Offset.X) > 5 && heading.X == MathF.Sign(spring.Offset.X) && !dash) value += .65f;
                if (spring.Launch.X == 0 && MathF.Abs(spring.Offset.X) <= 7 && spring.Offset.Y >= 0 && candidate == Move.None && player.Speed.Y >= 0)
                    value += .75f;
                if (spring.Offset.Y < -8 && jump && !dash && player.OnGround(2)) value += .5f;
            }
            prior[i] = value;
        }
    }

    private static bool MatchesLanding(Move candidate, Player player, PlatformVision.Landing plan) {
        if (candidate == Move.Jump) return MathF.Abs(plan.Target.X - player.CenterX) <= MathF.Max(8, plan.Platform.Width * .35f);
        return candidate == (plan.Target.X >= player.CenterX ? Move.Right | Move.Jump : Move.Left | Move.Jump);
    }

    private static bool DashBlocked(Player player, Vector2 heading) {
        // A dash may break a moving block. Test only permanent tiles and spikes in its first few frames.
        if (heading == Vector2.Zero) return true;
        heading.Normalize();
        for (int distance = 4; distance <= 18; distance += 3) {
            Vector2 point = player.Position + heading * distance;
            if (player.CollideCheck<SolidTiles>(point) || player.CollideCheck<Spikes>(point)) return true;
        }
        return false;
    }

    private long PackCell(Player p, int state) {
        uint x = (uint)((int)(p.X - bounds.Left) / 10) & 0xfff;
        uint y = (uint)((int)(p.Y - bounds.Top) / 10) & 0xfff;
        uint motion = (uint)((p.Speed.Y < -25 ? 0 : p.Speed.Y > 25 ? 2 : 1) + (p.Dashes > 0 ? 3 : 0));
        return (long)x | ((long)y << 12) | ((long)motion << 24) | ((long)(state & 31) << 28);
    }

    private void InputUpdate(On.Monocle.MInput.orig_UpdateVirtualInputs orig) {
        restoreMotorInput?.Invoke();
        restoreMotorInput = null;
        if (Engine.Scene is not Level level || !Controls(level) || level.Paused || Engine.Commands.Open) {
            orig();
            return;
        }
        Move action = Engine.FreezeTimer > 0 ? previousMove : Think(level);
        if (practice is { Result: null } run && training!.Active) run.Frames++;
        if (chapterPractice is { } chapterRun && (chapterRun.Frames > 0 || training!.Active || level.InCutscene)) chapterRun.Frames++;
        if (reset && level.Tracker.GetEntity<Player>() is { Dead: false } player) {
            reset = false;
            forcingRetry = true;
            try { player.Die(Vector2.Zero, true, true); }
            finally { forcingRetry = false; }
        }
        var keyboard = MInput.Keyboard;
        KeyboardState original = keyboard.CurrentState, originalPrevious = keyboard.PreviousState;
        keyboard.CurrentState = motorStates[(int)action];
        keyboard.PreviousState = motorStates[(int)previousMove];
        previousMove = action;
        var x = GameInput.MoveX; var y = GameInput.MoveY; var aim = GameInput.Aim;
        var jump = GameInput.Jump; var dash = GameInput.Dash; var grab = GameInput.Grab;
        var confirm = GameInput.MenuConfirm;
        var oldX = (x.Negative, x.Positive, x.NegativeAlt, x.PositiveAlt);
        var oldY = (y.Negative, y.Positive, y.NegativeAlt, y.PositiveAlt);
        var oldAim = (aim.Left, aim.Right, aim.Up, aim.Down, aim.LeftAlt, aim.RightAlt, aim.UpAlt, aim.DownAlt);
        var oldButtons = (jump.Binding, dash.Binding, grab.Binding, confirm.Binding);
        GrabModes grabMode = Settings.Instance.GrabMode;
        (x.Negative, x.Positive, x.NegativeAlt, x.PositiveAlt) = (MotorBindings[0], MotorBindings[1], Empty, Empty);
        (y.Negative, y.Positive, y.NegativeAlt, y.PositiveAlt) = (MotorBindings[2], MotorBindings[3], Empty, Empty);
        (aim.Left, aim.Right, aim.Up, aim.Down) = (MotorBindings[0], MotorBindings[1], MotorBindings[2], MotorBindings[3]);
        (aim.LeftAlt, aim.RightAlt, aim.UpAlt, aim.DownAlt) = (Empty, Empty, Empty, Empty);
        (jump.Binding, dash.Binding, grab.Binding) = (MotorBindings[4], MotorBindings[5], MotorBindings[6]);
        confirm.Binding = level.InCutscene ? MotorBindings[4] : Empty;
        Settings.Instance.GrabMode = GrabModes.Hold;
        // VirtualButton.Check also reads its binding during the later entity update.
        restoreMotorInput = () => {
            (x.Negative, x.Positive, x.NegativeAlt, x.PositiveAlt) = oldX;
            (y.Negative, y.Positive, y.NegativeAlt, y.PositiveAlt) = oldY;
            (aim.Left, aim.Right, aim.Up, aim.Down, aim.LeftAlt, aim.RightAlt, aim.UpAlt, aim.DownAlt) = oldAim;
            (jump.Binding, dash.Binding, grab.Binding, confirm.Binding) = oldButtons;
            Settings.Instance.GrabMode = grabMode;
            keyboard.CurrentState = original;
            keyboard.PreviousState = originalPrevious;
        };
        orig();
    }

    private sealed class StatusHud(FlyModule owner) : Entity {
        public override void Added(Scene scene) {
            base.Added(scene);
            Tag = Tags.HUD | Tags.Global | Tags.PauseUpdate | Tags.TransitionUpdate;
            Depth = -100000;
        }

        public override void Render() {
            if (owner.training is not { } learner || owner.brain is not { } network) return;
            const int left = 36, top = 32, width = 540;
            RoomPractice? run = owner.practice;
            ChapterPractice? chapterRun = owner.chapterPractice;
            bool timed = run != null || chapterRun != null;
            bool showPlatform = owner.platforms.Visible || owner.platforms.HasCommitment || owner.platforms.Landings > 0;
            bool showSpring = owner.springTarget != null || owner.springBounces > 0;
            int height = 280 + (timed ? 29 : 0) + (showPlatform ? 24 : 0) + (showSpring ? 24 : 0);
            var mint = new Color(149, 240, 183);
            Draw.Rect(left, top, width, height, new Color(10, 20, 27) * .92f);
            Draw.Rect(left, top, 4, height, mint);
            string heading = chapterRun != null ? $"CHAPTER / ROOM {owner.room}"
                : run != null ? $"PRACTICE / {run.Name}" : owner.campaign != null
                ? $"CAMPAIGN {owner.area + 1}/{CampaignProgress.LastChapter + 1} / {owner.room}"
                : $"FLYCELESTE / ROOM {owner.room}";
            Text(heading, left + 17, top + 10, .62f, mint);
            Text($"{owner.multiplier}x   VOL {owner.volume}%", left + 362, top + 12, .50f, Color.White);
            int runs = chapterRun == null ? learner.Runs : learner.ChapterAttempts;
            Text($"RUNS {runs}   ATTEMPTS {learner.TotalAttempts}   CLEARS {learner.Completions}", left + 17, top + 41, .51f, Color.White);
            long score = learner.Score - (chapterRun?.StartingScore ?? 0);
            int deaths = learner.Deaths - (chapterRun?.StartingDeaths ?? 0);
            string change = learner.LastResult switch {
                AttemptResult.Clear => $"+{Training.RoomClearPoints}",
                AttemptResult.Death => $"-{Training.DeathPoints}",
                _ => "--"
            };
            Text($"SCORE {score}   DEATHS {deaths}   TOTAL {learner.TotalScore}", left + 17, top + 69, .49f, Color.White);
            string reward = FormattableString.Invariant($"{learner.LastReward:+0.00;-0.00;0.00}");
            Text($"LAST {change}   LEARNING {reward}   ACTIONS {learner.LastCreditCount}", left + 17, top + 93, .45f, Color.White);
            if (timed) {
                RoomTimes? times = chapterRun != null ? learner.ChapterTime : learner.GetTimes(run!.Name, run.SpawnKey);
                int elapsed = chapterRun?.Frames ?? run!.Frames;
                Text($"TIME {FormatTime(elapsed)}   LAST {FormatTime(times?.LastFrames ?? 0)}   BEST {FormatTime(times?.BestFrames ?? 0)}",
                    left + 17, top + 122, .48f, Color.White);
            }
            int brainY = top + (timed ? 150 : 121);
            Text($"BRAIN   {network.ActiveNeurons}/{network.Neurons} ACTIVE   {network.Spikes} SPIKES", left + 17, brainY, .47f, mint);
            Text($"MOVEMENT READOUT {network.ReadoutNeurons} NEURONS", left + 17, brainY + 23, .43f, mint);
            string tech = !owner.techniquesEnabled ? "OFF" : !learner.ClearedCurrentRoom ? "AFTER CLEAR" : owner.speedMoves.Last?.ToString().ToUpperInvariant() ?? "ON";
            Text($"TECH {tech}   BOOSTS {owner.speedMoves.Landed}   CTRL+T", left + 17, brainY + 48, .45f, mint);
            string memory = owner.saveFailed ? "SAVE ERROR" : $"MEMORY {learner.ArchivedCells}   SHARED {learner.SharedUpdates}";
            Text(memory, left + 17, brainY + 72, .45f, owner.saveFailed ? Color.OrangeRed : Color.White);
            if (showPlatform) {
                string status = owner.platforms.HasCommitment ? "IN FLIGHT" : owner.platforms.Target is { } plan
                    ? plan.Wait > 0 ? "WAIT" : "JUMP WINDOW" : "TRACKING";
                Text($"PLATFORM {status}   LANDED {owner.platforms.Landings}", left + 17, brainY + 96, .45f, mint);
            }
            if (showSpring)
                Text($"SPRING {owner.springTarget?.Direction ?? "--"}   BOUNCES {owner.springBounces}", left + 17,
                    brainY + (showPlatform ? 120 : 96), .45f, mint);
            int chartX = left + 17, chartY = top + height - 14;
            Draw.Rect(chartX, chartY - 40, 504, 40, new Color(27, 46, 51));
            int peak = 1;
            for (int i = 0; i < owner.spikeSamples; i++) peak = Math.Max(peak, owner.spikeHistory[i]);
            for (int i = 0; i < owner.spikeSamples; i++) {
                int slot = (owner.spikeIndex - owner.spikeSamples + i + owner.spikeHistory.Length) % owner.spikeHistory.Length;
                int h = owner.spikeHistory[slot] * 36 / peak;
                if (h > 0) Draw.Rect(chartX + i * 7, chartY - h, 5, h, mint * (.45f + .55f * (i + 1) / owner.spikeSamples));
            }
        }

        private static void Text(string text, float x, float y, float scale, Color color) =>
            ActiveFont.Draw(text, new Vector2(x, y), Vector2.Zero, new Vector2(scale), color);

        private static string FormatTime(int frames) => frames == 0 ? "--" : FormattableString.Invariant($"{frames / 60f:F2}s");
    }

    private sealed class ProgressMarkers(FlyModule owner) : Entity {
        public override void Added(Scene scene) {
            base.Added(scene);
            Tag = Tags.Global | Tags.TransitionUpdate;
            Depth = -100010;
        }

        public override void Render() {
            if (owner.training is not { } learner || Scene is not Level level || level.Session.Level != owner.room) return;
            if (learner.GetBestPoint(owner.room) is { } best) {
                Vector2 point = new(best.X, best.Y);
                Draw.Circle(point, 3, Color.Gold, 8);
                Draw.Line(point - new Vector2(0, 4), point - new Vector2(0, 12), Color.Gold);
                Draw.Rect(point.X, point.Y - 12, 5, 3, Color.Gold);
            }
            if (owner.platforms.Target is { } plan) {
                Color blue = plan.Wait > 0 ? Color.LightSkyBlue * .6f : Color.LightSkyBlue;
                Draw.Line(plan.Target - new Vector2(5, 1), plan.Target + new Vector2(5, -1), blue);
                Draw.Line(plan.Target - new Vector2(0, 4), plan.Target + new Vector2(0, 2), blue);
            }
        }
    }
}
