using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

// Game time is the audio clock (Synth.Clock), so steps land on what the player hears.
public partial class Game : Node2D
{
    // Warn = attack-tile highlight, Muted = whiffs and lost hearts
    sealed record Palette(Color Bg, Color Tile, Color Line, Color Hero, Color Enemy, Color Warn, Color Muted, Color Slow, Color Str);
    static readonly Palette Light = new(new("F2EDE4"), new("FFFDF8"), new("1D1B19"), new("2F4BE0"), new("E0402A"), new("FFD866"), new("8A847B"), new("8E44D9"), new("2E9E5B"));
    static readonly Palette Dark = new(new("15161A"), new("23252B"), new("E9E4DA"), new("6C86FF"), new("FF5A47"), new("6B5718"), new("7D7A74"), new("B98CFF"), new("5FD38D"));
    Palette C = Light;

    const int MaxBpm = 300;                                          // past this, a new lap starts
    const int Arm = 4;
    static readonly Vector2[] Dirs = { Vector2.Up, Vector2.Down, Vector2.Left, Vector2.Right };
    enum Dir { Up, Down, Left, Right }
    enum State { Title, Play, Paused, Ready, Name, Over, Scores }    // Ready = GET READY count-in after a pause, Name = high score entry, Scores = table from the title

    sealed class Enemy { public Dir Dir; public int D, From, Next, Due, Span; public bool Slow; public double T; public Enemy Front, Back; public object Ouch; }
    sealed record Beat(double T, int B, double Spb);
    sealed class Fx { public Dir Dir; public double T; public bool Hit, Poof; }

    Synth synth;
    State state = State.Title;
    bool Live => state is State.Play or State.Ready;
    readonly List<Enemy> enemies = new();
    readonly List<Beat> queue = new();
    readonly List<Fx> fx = new();
    int score, best, bestBpm, bestLap, endBpm, endLap, unlocked, startLap, lives, combo, beat, lap, lapB, lastB;
    double bpm, nextBeat, lastT = double.NaN, lastSpb, lapT = -9, shake, overAt, countT, countSpb = 1;
    double now;
    double Wall => Time.GetTicksUsec() / 1e6;

    static readonly (string Key, string Label)[] Options =
        { ("sound", "Sound"), ("pulse", "Pulsing effects"), ("particles", "Particles"), ("haptics", "Haptic feedback"), ("dark", "Dark mode"), ("fancy", "Fancy graphics") };
    readonly Dictionary<string, bool> opt = new() { ["sound"] = true, ["pulse"] = true, ["particles"] = true, ["haptics"] = true, ["dark"] = false, ["fancy"] = false };
    // Settings with more than two values, shown as [< value >]; Note = small text under the label
    static readonly (string Key, string Label, string Note, string[] Values)[] Choices =
    {
        ("filter", "Color filter", null, new[] { "Off", "Deuteranopia", "Protanopia", "Tritanopia", "High contrast" }),
        ("placement", "Board", "landscape only", new[] { "Centered", "Left", "Right" }),
    };
    readonly Dictionary<string, int> choice = new() { ["filter"] = 0, ["placement"] = 0 };
    static int MenuRows => Options.Length + Choices.Length;          // then CLOSE

    // U = UI scale: 1 at the default 540×960 window, grows with the board. BX, BY = board center.
    // side: 0 = board centered, HUD in its corners; 1/2 = board in the left/right half (landscape), HUD in the other half at HX.
    float U, W, H, T, CX, CY, P, BX, BY, HX;
    int side;
    FontFile font;
    SystemFont emojiFont;
    readonly Dictionary<int, Font> weights = new();

    public override void _Ready()
    {
        var player = new AudioStreamPlayer();
        AddChild(player);
        nameInput = new LineEdit { MaxLength = 4, Visible = false, Modulate = Colors.Transparent, ContextMenuEnabled = false };
        nameInput.TextChanged += t =>
        {
            var clean = new string(t.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
            if (clean != t) { nameInput.Text = clean; nameInput.CaretColumn = clean.Length; }
        };
        nameInput.TextSubmitted += _ => SaveName();
        AddChild(nameInput);
        synth = new Synth(player);
        font = GD.Load<FontFile>("res://fonts/SpaceGrotesk.woff2");
        emojiFont = new SystemFont { FontNames = new[] { "Segoe UI Emoji", "Apple Color Emoji", "Noto Color Emoji" } };
        foreach (var k in Emoji.Keys)
            if (ResourceLoader.Exists($"res://art/{k}.png")) art[k] = GD.Load<Texture2D>($"res://art/{k}.png");
        LoadSave();
        Apply();
        ToTitle();
    }

    void Start()
    {
        foreach (var e in enemies) synth.Cancel(e.Ouch);
        enemies.Clear(); queue.Clear(); fx.Clear(); ClearHold();
        score = 0; lives = 4; combo = 0; beat = 0; shake = 0; lapB = 0; lapT = -9;
        lap = startLap; skipped = lap > 0; bpm = LapBpm(lap);
        lastT = double.NaN; lastSpb = 0;
        nextBeat = synth.Clock + 0.3;
        state = State.Play;
    }

    // The menu board: the selected lap's enemies at 90 BPM over kick and bass, with nothing to lose.
    void ToTitle()
    {
        foreach (var e in enemies) synth.Cancel(e.Ouch);
        enemies.Clear(); fx.Clear(); typed.Clear(); ClearHold();
        lap = startLap; bpm = 90; beat = 0; lapB = 0; lapT = -9; lastT = double.NaN; lastSpb = 0;
        state = State.Title;
        Resync();
    }

    void Resync()                                                    // back from an overlay: the menu board picks its beat up from now
    {
        queue.Clear();
        nextBeat = synth.Clock + 0.2;
        foreach (var e in enemies) { synth.Cancel(e.Ouch); e.Ouch = null; }   // skipped beats: these hurt without a booked sound
        foreach (var v in holdVoices) synth.Cancel(v);
        holdVoices.Clear();
    }

    bool skipped;                                                    // started past lap 1: no high scores
    static double LapBpm(int l) => l > 0 ? Math.Min(240, 150 + 15 * (l - 1)) : 90;

    // Synth callback: book every beat that starts before `until`.
    void Book(double until)
    {
        if (!Live && state != State.Title) return;
        while (nextBeat < until)
        {
            double spb = 60 / bpm;
            BookBeat(nextBeat, beat, spb);
            queue.Add(new Beat(nextBeat, beat, spb));
            nextBeat += spb; beat++;
            if (state == State.Title) continue;
            if (beat % 16 == 0) bpm += 6;
            if (bpm > MaxBpm)
            {
                lap++; lapB = beat; lapT = nextBeat;
                bpm = LapBpm(lap);
            }
        }
    }

    static readonly double[] Bass = { 55, 55, 65.4, 82.4, 43.7, 43.7, 49, 49 };
    static readonly double[] Lead = { 440, 523, 659, 523, 349, 440, 392, 494 };
    double Transpose => Math.Pow(2, lap % 12 / 12.0);

    // One new layer joins at every speed-up (every 16 beats); after a lap the song rebuilds from the lead layer.
    void Music(double t, int b, double spb)
    {
        int L = state == State.Title ? 0 : ((b - lapB) >> 4) + (lap > 0 ? 2 : 0);
        double k = Transpose;
        synth.Kick(t);
        synth.Tone(t, Bass[b % 8] * k, Synth.Wave.Saw, 0.3, spb * 0.9, 600);
        if (L >= 1)
        {
            synth.Hiss(t + spb / 2, 7000, 0.22, 0.05);               // offbeat hat
            if (b % 2 == 1) synth.Hiss(t, 1500, 0.45, 0.15);         // snare on 2 & 4
        }
        if (L >= 2 && b % 2 == 0) synth.Tone(t, Lead[b / 2 % 8] * k, Synth.Wave.Square, 0.07, spb * 0.5, 2500);   // lead
        if (L >= 3) foreach (var o in new[] { 0.25, 0.75 }) synth.Hiss(t + spb * o, 9000, 0.1, 0.03);              // 16th hats
        if (L >= 4) synth.Tone(t + spb / 2, Bass[b % 8] * 2 * k, Synth.Wave.Saw, 0.15, spb * 0.4, 900);           // offbeat bass octave
        if (L >= 5) for (int i = 0; i < 4; i++)                                                                   // 16th arpeggio
            synth.Tone(t + i * spb / 4, Lead[(b * 4 + i) % 8] * 2 * k, Synth.Wave.Triangle, 0.04, spb * 0.2, 6000);
        if (L >= 6 && b % 2 == 1) synth.Tone(t + spb / 2, Lead[(b + 3) % 8] * k, Synth.Wave.Square, 0.05, spb * 0.4, 3000);   // counter-melody
        if (L >= 7 && b % 16 == 0) synth.Hiss(t, 3000, 0.5, 1.2);                                                 // crash every 4 bars
    }
    void SfxHit() => synth.Tone(now, 880 * Transpose, Synth.Wave.Triangle, 0.4, 0.12, 5000);
    object SfxHurt(double t) => synth.Tone(t, 90 * Transpose, Synth.Wave.Square, 0.5, 0.35, 800);

    // Sounds due on a known beat are booked with it, ahead of the audio buffer, and cancelled if they don't happen:
    // the hurt of an enemy arriving on this beat (at the end of its late window) and the notes of a held string.
    void BookBeat(double t, int b, double spb)
    {
        Music(t, b, spb);
        foreach (var e in enemies.Where(e => e.D >= 1 && e.Next + (e.D - 1) * (e.Slow ? 2 : 1) == b))
            e.Ouch = SfxHurt(t + Math.Min(0.12, 0.35 * spb));
        HoldNote(b, t);
    }

    const int PipCount = 8, MaxSteps = 9;
    int Steps => Math.Min(MaxSteps, combo / PipCount);
    int Mult => (Steps + 1) * (lap + 1);
    int Pips => Steps == MaxSteps ? PipCount : combo % PipCount;

    // Hit window is centered on the beat: a swing up to Grace early or late still counts.
    double Grace => Math.Min(0.12, 0.35 * 60 / bpm);
    double NextStepT => queue.Count > 0 ? queue[0].T : nextBeat;
    int NextStepB => queue.Count > 0 ? queue[0].B : beat;
    int LapAt(double t) => t >= lapT ? lap : lap - 1;               // lap is bumped when booked, ahead of being heard
    int ShownBpm => (int)Math.Round(lastSpb > 0 ? 60 / lastSpb : bpm);   // tempo of the beat being heard, not the one booked ahead
    int CountDots => (int)Math.Clamp(Math.Floor((now - countT) / countSpb) + 1, 0, 4);

    void Step(int b, double t)
    {
        foreach (var e in enemies.Where(e => e.Next <= b)) { e.From = e.D; e.D--; e.T = t; e.Next = b + (e.Slow ? 2 : 1); }
        if (hold != null && b > holdDue) { if (HoldDown || holdSafe) HoldBeat(hold.D <= 1); else Drop(); }
        if (b < 2) return;
        // fewer empty beats past 200 BPM
        double p = Math.Min(0.8, 0.35 + b * 0.004) + 0.15 * Math.Clamp((ShownBpm - 200) / 100.0, 0, 1);
        if (GD.Randf() >= p) return;
        // From lap 2 some enemies step every other beat, from lap 3 some come in pairs on a string held for 2 or 4 beats.
        // Nothing spawns where it would catch up with a slow one, and only one enemy at a time stands on an attack tile:
        // each books its first beat there (Due) and Span beats after it (a slow one's second beat, a string's hold).
        int l = LapAt(t);
        float roll = GD.Randf();
        bool slow = l >= 1 && roll < 0.2f;
        int len = !slow && l >= 2 && roll < 0.325f ? (GD.Randf() < 0.5f ? 2 : 4) : 0;
        int every = slow ? 2 : 1, due = b + every * (Arm - 1), span = slow ? 1 : len;
        var free = Enum.GetValues<Dir>().Where(d => !enemies.Any(e => e.Dir == d && (e.Slow || slow && e.D > Arm))).ToArray();
        if (free.Length == 0 || enemies.Any(e => due <= e.Due + e.Span && e.Due <= due + span)) return;
        var dir = free[GD.RandRange(0, free.Length - 1)];
        var front = new Enemy { Dir = dir, D = Arm, From = Arm + 1, T = t, Next = b + every, Due = due, Span = span, Slow = slow };
        enemies.Add(front);
        if (len > 0)                                                 // the back dude waits off the board, len tiles behind
            enemies.Add(front.Back = new Enemy { Dir = dir, D = Arm + len, From = Arm + len + 1, T = t, Next = b + 1, Due = due + len, Front = front });
    }

    // An enemy that reaches the player only hurts once the late window has passed.
    void ResolveHits()
    {
        var reached = enemies.Where(e => e.D <= 0 && now >= e.T + Grace).ToList();
        if (reached.Count == 0) return;
        foreach (var e in reached) if (e.Back != null) e.Back.Front = null;   // a missed front dude drops the string
        enemies.RemoveAll(reached.Contains);
        Hurt(reached.Count, !reached.Any(e => e.Ouch != null));
    }

    void Hurt(int n, bool sfx)
    {
        combo = 0; shake = 12 * U;
        if (sfx) SfxHurt(now);
        if (state == State.Title) return;                            // the menu board can't be lost
        lives -= n;
        if (lives > 0) return;
        ClearHold();
        overAt = Wall; newRank = -1;
        endBpm = ShownBpm; endLap = LapAt(now);
        if (!skipped && (endLap, endBpm).CompareTo((bestLap, bestBpm)) > 0) { (bestLap, bestBpm) = (endLap, endBpm); Save(); }
        if (MakesBoard) AskName(); else state = State.Over;
    }

    // Hitting a string's front dude starts a hold: each beat held counts as a hit, and the back dude's arrival ends it.
    Enemy hold;
    Dir holdDir;
    int holdDue, holdEnd;
    bool holdSafe;                                                   // let go just before the end: counts as held
    readonly List<object> holdVoices = new();
    bool HoldDown => fingers.Count > 0 || held.Any(k => Keys[k] == holdDir);

    void StartHold(Enemy back, Dir dir, int due)
    {
        hold = back; holdDir = dir; holdDue = due; holdSafe = false;
        holdEnd = back.Next + back.D - 2;                            // the beat it steps onto the attack tile
        foreach (var q in queue) HoldNote(q.B, q.T);                 // beats booked before the hit
    }

    void HoldNote(int b, double t)
    {
        if (hold == null || b <= holdDue || b > holdEnd) return;
        double k = Transpose;
        if (b < holdEnd) { holdVoices.Add(synth.Tone(t, 440 * Math.Pow(2, (b - holdDue) * 2 / 12.0) * k, Synth.Wave.Square, 0.12, 0.08, 3000)); return; }
        holdVoices.Add(synth.Tone(t, 880 * k, Synth.Wave.Triangle, 0.4, 0.12, 5000));
        holdVoices.Add(synth.Tone(t, 1760 * k, Synth.Wave.Triangle, 0.25, 0.2, 8000));
    }

    void HoldBeat(bool last)
    {
        if (state == State.Play) { combo++; score += 10 * Mult; if (!skipped && score > best) { best = score; Save(); } }
        if (!last) return;
        Discard(hold);
        hold = null; holdVoices.Clear();
        if (opt["particles"]) fx.Add(new Fx { Dir = holdDir, T = Wall, Poof = true });
    }

    void ClearHold()
    {
        foreach (var v in holdVoices) synth.Cancel(v);
        holdVoices.Clear();
        hold = null;
    }

    void Drop()                                                      // let go early: the string is lost, the back dude walks on alone
    {
        hold.Front = null;
        ClearHold();
        Hurt(1, true);
    }

    void LetGo()
    {
        if (hold == null || HoldDown || state is not (State.Play or State.Title)) return;   // paused: checked again on the next beat
        if (hold.D == 2 && NextStepT - now <= Grace) holdSafe = true;
        else Drop();
    }

    void Discard(Enemy e)                                            // gone without hurting: its booked hurt never plays
    {
        synth.Cancel(e.Ouch);
        enemies.Remove(e);
    }

    // Arcade-style high score table: top 5 on this device, under names of up to 4 letters or digits.
    // An invisible text field over the four boxes does the typing, so phones open their on-screen keyboard.
    const int BoardSize = 5;
    readonly List<(string Name, int Score, int Bpm, int Lap)> board = new();   // Bpm and Lap = where the run ended
    LineEdit nameInput;
    int newRank = -1;
    bool MakesBoard => !skipped && score > 0 && (board.Count < BoardSize || score > board[^1].Score);
    Rect2 NameBoxes => new(CX - T * 2.1f, H / 2 - T * 0.45f, T * 4.2f, T * 0.9f);
    Rect2 SaveRect => new(CX - T * 1.5f, H / 2 + T, T * 3, T * 0.8f);

    void AskName()
    {
        state = State.Name;
        nameInput.Text = "";
        nameInput.Show();
        nameInput.GrabFocus();
    }

    void SaveName()
    {
        if (nameInput.Text.Length == 0 || Wall - overAt < 0.8) return;   // a tap meant for the game doesn't save by accident
        newRank = board.FindIndex(b => score > b.Score);
        if (newRank < 0) newRank = board.Count;
        board.Insert(newRank, (nameInput.Text, score, endBpm, endLap));
        if (board.Count > BoardSize) board.RemoveAt(BoardSize);
        nameInput.ReleaseFocus(); nameInput.Hide();
        state = State.Over; overAt = Wall;
        Save();
    }

    void TrySwipe(Vector2 p)
    {
        var d = p - touchStart;
        if (swiped || state is not (State.Play or State.Title) || d.Length() < Math.Max(20 * U, T * 0.4f)) return;
        swiped = true;
        Swing(Math.Abs(d.X) > Math.Abs(d.Y) ? (d.X > 0 ? Dir.Right : Dir.Left) : (d.Y > 0 ? Dir.Down : Dir.Up));
    }

    void Swing(Dir dir)
    {
        if (state is not (State.Play or State.Title)) return;
        if (state == State.Title) Konami(dir);
        // reach: tile 1, plus tile 2 if the beat that brings it in is within the early window
        bool early = NextStepT - now <= Grace;
        var target = enemies.Where(e => e.Dir == dir && (e.D <= 1 || early && e.D == 2 && e.Next <= NextStepB)).OrderBy(e => e.D).FirstOrDefault();
        fx.Add(new Fx { Dir = dir, T = Wall, Hit = target != null });
        if (target == null) { combo = 0; return; }
        Discard(target);
        if (target.Back != null) StartHold(target.Back, dir, target.Due);
        SfxHit();
        if (opt["haptics"]) Input.VibrateHandheld(25);
        if (opt["particles"]) fx.Add(new Fx { Dir = dir, T = Wall, Poof = true });
        if (state != State.Play) return;                             // the menu board keeps no score
        combo++; score += 10 * Mult;
        if (!skipped && score > best) { best = score; Save(); }
    }

    static readonly Dir[] Code = { Dir.Up, Dir.Up, Dir.Down, Dir.Down, Dir.Left, Dir.Right, Dir.Left, Dir.Right };
    readonly List<Dir> typed = new();
    void Konami(Dir d)                                               // swiped on the menu board: unlocks laps up to 7
    {
        typed.Add(d);
        if (typed.Count > Code.Length) typed.RemoveAt(0);
        if (unlocked >= 6 || !typed.SequenceEqual(Code)) return;
        unlocked = 6; SetLap(6);
        for (int i = 0; i < 4; i++) synth.Tone(now + i * 0.09, 523 * Math.Pow(2, i * 4 / 12.0), Synth.Wave.Square, 0.12, 0.12, 4000);
    }

    // The settings menu opens from the gear during play (pausing it) or on the title screen.
    State pausedFrom;
    bool Settings => state == State.Paused;
    bool OnTitle => state is State.Title or State.Scores || Settings && pausedFrom == State.Title;

    void Pause()
    {
        if (!Live && state != State.Title) return;
        if (Live) synth.Pause();
        pausedFrom = state;
        state = State.Paused; held.Clear(); fingers.Clear(); focus = MenuRows;
    }

    // Resume with a 4-beat GET READY count-in on the paused song's beat grid, then play on the beat after.
    void Resume()
    {
        if (state != State.Paused) return;
        if (pausedFrom == State.Title) { state = State.Title; Resync(); return; }
        synth.Resume();
        now = synth.Clock;
        double g0 = NextStepT, spb = queue.Count > 0 ? queue[0].Spb : 60 / bpm;
        countT = g0 - Math.Floor((g0 - now) / spb) * spb;            // next grid beat (paused mid count-in: g0 is up to 4 beats away)
        countSpb = spb;
        double shift = countT + 4 * spb - g0;
        for (int i = 0; i < queue.Count; i++)
        {
            var q = queue[i] = queue[i] with { T = queue[i].T + shift };
            BookBeat(q.T, q.B, q.Spb);
        }
        nextBeat += shift; lapT += shift;
        foreach (var e in enemies.Where(e => e.D <= 0)) { e.T += shift; e.Ouch = SfxHurt(e.T + Grace); }   // an enemy in its late window keeps that window
        for (int i = 0; i < 4; i++) synth.Tone(countT + i * spb, i == 3 ? 1320 : 880, Synth.Wave.Square, 0.1, 0.06, 4000);
        state = State.Ready;
    }

    // Color filters: hero, enemy and attack-tile colors from color-blind-safe sets (based on Okabe-Ito).
    // High contrast drops color altogether, for achromatopsia and low vision.
    Palette Pal(bool d)
    {
        var p = d ? Dark : Light;
        Color Pick(string light, string dark) => new(d ? dark : light);
        return choice["filter"] switch
        {
            1 => p with { Hero = Pick("0072B2", "56B4E9"), Enemy = Pick("D55E00", "F0803C"), Warn = Pick("F0E442", "5C5418"), Slow = Pick("CC79A7", "E3A3C7"), Str = Pick("009E73", "3CC9A0") },
            2 => p with { Hero = Pick("0072B2", "56B4E9"), Enemy = Pick("E69F00", "F5B041"), Warn = Pick("BFE3F7", "1F4A5E"), Slow = Pick("CC79A7", "E3A3C7"), Str = Pick("009E73", "3CC9A0") },
            3 => p with { Hero = Pick("00796B", "2EC4B6"), Enemy = Pick("D7191C", "FF4D4D"), Warn = Pick("B8E6E6", "1E4D4D"), Slow = Pick("5C3A1E", "C49A6C"), Str = Pick("3A3A3A", "CFCFCF") },
            4 => d ? new(new("000000"), new("000000"), new("FFFFFF"), new("FFFFFF"), new("FFFFFF"), new("5E5E5E"), new("A6A6A6"), new("FFFFFF"), new("FFFFFF"))
                   : new(new("FFFFFF"), new("FFFFFF"), new("000000"), new("000000"), new("000000"), new("9E9E9E"), new("595959"), new("000000"), new("000000")),
            _ => p,
        };
    }

    static string LapTag(int l) => l > 0 ? $" (LAP {l + 1})" : "";

    // Each lap tints the background: soft in light mode, barely there in dark. Hues steer clear of each filter's
    // hero, enemy and attack colors and step in lightness too, so color-blind players still see the change.
    static readonly int[][] LapHues =
    {
        new[] { 150, 265, 25, 205 },                                 // mint, lavender, peach, sky
        new[] { 205, 45, 265, 180 },
        new[] { 205, 45, 265, 180 },
        new[] { 340, 160, 280, 40 },
    };
    static readonly float[] LapV = { 0.93f, 0.89f, 0.96f, 0.91f };
    Color LapBg(int l)
    {
        int f = choice["filter"];
        if (l <= 0 || f >= LapHues.Length) return C.Bg;              // high contrast stays black and white
        int i = (l - 1) % LapV.Length;
        return opt["dark"] ? Color.FromHsv(LapHues[f][i] / 360f, 0.3f, LapV[i] * 0.13f)
                           : Color.FromHsv(LapHues[f][i] / 360f, 0.1f, LapV[i]);
    }

    void Apply()
    {
        C = Pal(opt["dark"]);
        synth.Volume = opt["sound"] ? 1 : 0;
    }

    public override void _Process(double delta)
    {
        var size = GetViewportRect().Size;
        W = size.X; H = size.Y;
        side = W > H ? choice["placement"] : 0;
        T = Math.Min((side == 0 ? W : W / 2) / 9.4f, H * 0.85f / 9);   // 9-tile board, 85% of the height at most
        U = T / 57.4f;                                               // phones misreport their density, the board size is reliable
        CX = W / 2; CY = H / 2;
        BX = side switch { 1 => W / 4, 2 => W * 3 / 4, _ => CX }; BY = CY;
        HX = side == 1 ? W * 3 / 4 : W / 4;
        P = Mathf.Round(T * 1.05f);
        if (opt["fancy"]) MakeBricks();
        if (state == State.Name) { nameInput.Position = NameBoxes.Position; nameInput.Size = NameBoxes.Size; }

        if (state != State.Paused) synth.Fill(Book);
        now = synth.Clock;
        if (Live || state == State.Title)
        {
            // during GET READY the queue sits 4 beats ahead, so nothing steps; swings open with the early window
            if (state == State.Ready && now >= countT + 4 * countSpb - Grace) state = State.Play;
            while (queue.Count > 0 && queue[0].T <= now)
            {
                var q = queue[0]; queue.RemoveAt(0);
                lastT = q.T; lastSpb = q.Spb; lastB = q.B;
                Step(q.B, q.T);
            }
            ResolveHits();
            if (Live && LapAt(now) > unlocked) { unlocked = startLap = LapAt(now); Save(); }
        }
        QueueRedraw();
    }

    readonly HashSet<int> fingers = new();
    readonly HashSet<Key> held = new();
    bool multi, keyFocus, consumed, swiped, gearDown;
    int focus;
    Vector2 touchStart;
    static readonly Dictionary<Key, Dir> Keys = new()
    {
        [Key.Up] = Dir.Up, [Key.Down] = Dir.Down, [Key.Left] = Dir.Left, [Key.Right] = Dir.Right,
        [Key.W] = Dir.Up, [Key.S] = Dir.Down, [Key.A] = Dir.Left, [Key.D] = Dir.Right,
    };

    public override void _UnhandledInput(InputEvent e)
    {
        if (e is InputEventScreenTouch touch)                        // mouse clicks arrive as touches too
        {
            if (touch.Pressed)
            {
                keyFocus = false;
                if (state == State.Paused) { MenuTap(touch.Position); consumed = true; return; }
                gearDown = (Live || state == State.Title) && PauseRect.HasPoint(touch.Position);
                fingers.Add(touch.Index);
                if (fingers.Count > 1) multi = true;                 // a second finger voids the whole gesture
                else { multi = false; swiped = false; touchStart = touch.Position; }
                return;
            }
            fingers.Remove(touch.Index);
            if (fingers.Count == 0) LetGo();
            if (consumed) { consumed = false; return; }              // this tap's press was a menu or gear tap
            if (state == State.Paused) return;
            if (state == State.Scores) { CloseScores(); return; }
            if (gearDown)
            {
                gearDown = false;
                if (!swiped && !multi && PauseRect.HasPoint(touch.Position)) { Pause(); return; }
            }
            if (state == State.Name) { if (SaveRect.HasPoint(touch.Position)) SaveName(); else nameInput.GrabFocus(); return; }
            if (state == State.Over) { if (Wall - overAt > 0.8) ToTitle(); return; }
            if (!multi) TrySwipe(touch.Position);                   // a flick too quick to report any drag
            if (state == State.Title && !swiped && !multi) TitleTap(touch.Position);
        }
        else if (e is InputEventScreenDrag drag && !multi && fingers.Count == 1)
            TrySwipe(drag.Position);                                 // swing as soon as the finger has moved far enough, not on lift
        else if (e is InputEventKey key)
        {
            if (!key.Pressed) { held.Remove(key.Keycode); LetGo(); return; }
            if (key.Echo) return;
            keyFocus = true;
            if (state == State.Paused) { MenuKey(key.Keycode); return; }
            if (state == State.Name) return;                         // the name field takes the typing
            if (state == State.Scores) { if (key.Keycode is Key.Escape or Key.Enter or Key.Space) CloseScores(); return; }
            if (key.Keycode is Key.Escape or Key.P) { Pause(); return; }
            if (state == State.Title)
            {
                if (key.Keycode is Key.Space or Key.Enter) { Start(); return; }
                if (unlocked > 0 && key.Keycode is Key.Q or Key.E) { ShiftLap(key.Keycode == Key.Q ? -1 : 1); return; }
                if (unlocked > 0 && key.Keycode == Key.R) { SetLap(0); return; }
            }
            else if (!Live) { if (key.Keycode is Key.Space or Key.Enter && Wall - overAt > 0.8) ToTitle(); return; }
            if (!Keys.TryGetValue(key.Keycode, out var dir)) return;
            held.Add(key.Keycode);
            if (held.Count == 1) Swing(dir);                         // ignored while another direction key is held
        }
    }

    public override void _Notification(int what)
    {
        if (what is (int)NotificationApplicationFocusOut or (int)NotificationApplicationPaused) { held.Clear(); if (Live) Pause(); }
    }

    // top-left of the screen, or the board's top outer corner when it sits in one half
    Rect2 PauseRect => side switch
    {
        1 => new(BX - 4.5f * T, BY - 4.5f * T, P, P),
        2 => new(BX + 4.5f * T - P, BY - 4.5f * T, P, P),
        _ => new(10 * U, 10 * U, P, P),
    };

    // Title: text above and controls below the board when there's room, else a column beside it.
    // Below the board: PLAY, the best score, the starting lap picker and the text under it.
    (bool Below, float X, float Wd, float Play, float Best, float Picker, float Note) TitleLayout()
    {
        float bottom = BY + 4.5f * T;
        if (BY - 4.5f * T - T * 1.9f >= 0)
        {
            float k = Math.Min(1, (H - bottom) / (T * 3.6f));
            return (true, CX, W * 0.9f, bottom + T * 0.9f * k, bottom + T * 1.75f * k, bottom + T * 2.45f * k, bottom + T * 3.2f * k);
        }
        float x = side == 0 ? (BX - 4.5f * T) / 2 : HX, w = (side == 0 ? BX - 4.5f * T : W / 2) * 0.85f;
        return (false, x, w, CY - T * 0.2f, CY + T * 0.65f, CY + T * 1.35f, CY + T * 2.1f);
    }

    Rect2 PlayRect
    {
        get
        {
            var l = TitleLayout();
            float w = Math.Min(T * 3, l.Wd);
            return new(l.X - w / 2, l.Play - T * 0.4f, w, T * 0.8f);
        }
    }

    // high scores: the gear's mirror image
    Rect2 ScoresRect => side switch
    {
        1 => new(BX + 4.5f * T - P, BY - 4.5f * T, P, P),
        2 => new(BX - 4.5f * T, BY - 4.5f * T, P, P),
        _ => new(W - 10 * U - P, 10 * U, P, P),
    };

    (Rect2 Box, Rect2 Redo, Vector2 Note, float Width) LapPicker()
    {
        var l = TitleLayout();
        float bw = T * 3, s = T * 0.6f, g = T * 0.15f, x0 = l.X - (bw + g + s) / 2;
        return (new(x0, l.Picker - s / 2, bw, s), new(x0 + bw + g, l.Picker - s / 2, s, s), new(l.X, l.Note), l.Wd);
    }

    void SetLap(int l)
    {
        startLap = l;
        if (state == State.Title) lap = l;
        Save();
    }

    void ShiftLap(int step) => SetLap((startLap + step + unlocked + 1) % (unlocked + 1));

    void TitleTap(Vector2 p)                                         // clean taps only: swipes play the board
    {
        if (PlayRect.Grow(T * 0.1f).HasPoint(p)) Start();
        else if (ScoresRect.HasPoint(p)) state = State.Scores;
        else PickLap(p);
    }

    void CloseScores() { state = State.Title; Resync(); }

    bool PickLap(Vector2 p)
    {
        if (unlocked == 0) return false;
        var (box, redo, _, _) = LapPicker();
        if (redo.Grow(T * 0.1f).HasPoint(p)) SetLap(0);
        else if (box.Grow(T * 0.1f).HasPoint(p)) ShiftLap(p.X < box.GetCenter().X ? -1 : 1);
        else return false;
        return true;
    }

    (Rect2 Win, Rect2[] Rows, Rect2 Resume) Menu()
    {
        float w = Math.Min(300 * U, W * 0.86f), h = (198 + 44 * MenuRows) * U, pad = 22 * U;
        var win = new Rect2(CX - w / 2, CY - h / 2, w, h);
        var rows = Enumerable.Range(0, MenuRows)
            .Select(i => new Rect2(win.Position.X + pad, win.Position.Y + 68 * U + i * 44 * U, w - 2 * pad, 44 * U)).ToArray();
        return (win, rows, new Rect2(win.Position.X + pad, win.End.Y - 70 * U, w - 2 * pad, 50 * U));
    }

    Rect2 ChoiceBox(Rect2 row) => new(row.End.X - 150 * U, row.GetCenter().Y - 15 * U, 150 * U, 30 * U);

    void Cycle(int c, int step)
    {
        var (k, _, _, values) = Choices[c];
        choice[k] = (choice[k] + step + values.Length) % values.Length;
        Apply(); Save();
    }

    void Activate(int i)
    {
        if (i >= MenuRows) { Resume(); return; }
        if (i >= Options.Length) { Cycle(i - Options.Length, 1); return; }
        var k = Options[i].Key;
        opt[k] = !opt[k];
        Apply(); Save();
    }

    void MenuTap(Vector2 p)
    {
        var (_, rows, resume) = Menu();
        if (resume.HasPoint(p)) Resume();
        for (int i = 0; i < Options.Length; i++) if (rows[i].HasPoint(p)) Activate(i);
        for (int c = 0; c < Choices.Length; c++)
        {
            var row = rows[Options.Length + c];
            if (row.HasPoint(p)) Cycle(c, p.X < ChoiceBox(row).GetCenter().X && ChoiceBox(row).HasPoint(p) ? -1 : 1);   // left half of the box goes back
        }
    }

    void MenuKey(Key k)
    {
        int n = MenuRows + 1;
        if (k is Key.Escape or Key.P) Resume();
        else if (k is Key.Up or Key.W) focus = (focus + n - 1) % n;
        else if (k is Key.Down or Key.S) focus = (focus + 1) % n;
        else if (k is Key.Enter or Key.KpEnter or Key.Space) Activate(focus);
        else if (focus >= Options.Length && focus < MenuRows && k is Key.Left or Key.A or Key.Right or Key.D) Cycle(focus - Options.Length, k is Key.Left or Key.A ? -1 : 1);
    }

    const string SavePath = "user://crossbeat.cfg";
    const int SaveVersion = 2;
    void LoadSave()
    {
        var cfg = new ConfigFile();
        cfg.Load(SavePath);
        foreach (var (k, _) in Options) opt[k] = cfg.GetValue("settings", k, opt[k]).AsBool();
        foreach (var (k, _, _, values) in Choices) choice[k] = Math.Clamp(cfg.GetValue("settings", k, 0).AsInt32(), 0, values.Length - 1);
        if (cfg.GetValue("save", "version", 1).AsInt32() < SaveVersion) { Save(); return; }
        best = cfg.GetValue("best", "score", 0).AsInt32();
        unlocked = cfg.GetValue("progress", "unlocked", 0).AsInt32();
        startLap = Math.Clamp(cfg.GetValue("progress", "start", 0).AsInt32(), 0, unlocked);
        bestBpm = cfg.GetValue("best", "bpm", 0).AsInt32();
        bestLap = cfg.GetValue("best", "lap", 0).AsInt32();
        var names = cfg.GetValue("leaderboard", "names", Array.Empty<string>()).AsStringArray();
        var scores = cfg.GetValue("leaderboard", "scores", Array.Empty<int>()).AsInt32Array();
        var bpms = cfg.GetValue("leaderboard", "bpms", Array.Empty<int>()).AsInt32Array();
        var laps = cfg.GetValue("leaderboard", "laps", Array.Empty<int>()).AsInt32Array();
        for (int i = 0; i < Math.Min(Math.Min(names.Length, scores.Length), BoardSize); i++)
            board.Add((names[i], scores[i], i < bpms.Length ? bpms[i] : 0, i < laps.Length ? laps[i] : 0));   // entries saved before BPM was tracked have none
    }
    void Save()
    {
        var cfg = new ConfigFile();
        cfg.SetValue("save", "version", SaveVersion);
        cfg.SetValue("best", "score", best);
        cfg.SetValue("best", "bpm", bestBpm);
        cfg.SetValue("best", "lap", bestLap);
        cfg.SetValue("progress", "unlocked", unlocked);
        cfg.SetValue("progress", "start", startLap);
        foreach (var (k, _) in Options) cfg.SetValue("settings", k, opt[k]);
        foreach (var (k, _, _, _) in Choices) cfg.SetValue("settings", k, choice[k]);
        cfg.SetValue("leaderboard", "names", board.Select(b => b.Name).ToArray());
        cfg.SetValue("leaderboard", "scores", board.Select(b => b.Score).ToArray());
        cfg.SetValue("leaderboard", "bpms", board.Select(b => b.Bpm).ToArray());
        cfg.SetValue("leaderboard", "laps", board.Select(b => b.Lap).ToArray());
        cfg.Save(SavePath);
    }

    // Fancy graphics (joke toggle): res://art/<name>.png, or the emoji if the file is missing
    static readonly Dictionary<string, string> Emoji = new()
        { ["hero-iddle"] = "🧍", ["hero-left"] = "🤺", ["hero-up"] = "🙆", ["hero-down"] = "🙇", ["enemy"] = "🏃" };
    readonly Dictionary<string, Texture2D> art = new();
    static readonly Color[] BrickShades = { new("7F3425"), new("923C2A"), new("A64430"), new("BA4C36"), new("C85841") };
    ImageTexture bricks;
    int brickSize;

    void MakeBricks()
    {
        int s = Math.Max(8, (int)Math.Round(T));
        if (s == brickSize) return;
        brickSize = s;
        var img = Image.CreateEmpty(s, s, false, Image.Format.Rgba8);
        img.Fill(new Color("B9B1A6"));                               // mortar
        float h = s / 4f, w = s / 2f, m = Math.Max(1, s * 0.03f);
        Rect2I R(float x, float y, float rw, float rh) => new((int)x, (int)y, (int)Math.Ceiling(rw), (int)Math.Ceiling(rh));
        for (int row = 0; row < 4; row++)
            for (int i = -1; i < 3; i++)
            {
                float bx = i * w + row % 2 * w / 2;
                var shade = BrickShades[Math.Abs(row * 7 + i * 13) % 5];
                img.FillRect(R(bx + m, row * h + m, w - 2 * m, h - 2 * m), shade);
                img.FillRect(R(bx + m, row * h + m, w - 2 * m, m * 1.5f), shade.Lerp(Colors.White, 0.15f));   // lit top edge
            }
        bricks = ImageTexture.CreateFromImage(img);
    }

    Vector2 shakeOff;

    // centered at `at`, fitted into an s×s box; flip mirrors it horizontally
    void Sprite(string k, Vector2 at, float s, bool flip = false)
    {
        DrawSetTransform(at + shakeOff, 0, new Vector2(flip ? -1 : 1, 1));
        if (art.TryGetValue(k, out var tex))
        {
            var sz = tex.GetSize() * Math.Min(s / tex.GetWidth(), s / tex.GetHeight());
            DrawTextureRect(tex, new Rect2(-sz / 2, sz), false);
        }
        else
        {
            int fs = (int)(s * 0.8f);
            float y = (emojiFont.GetAscent(fs) - emojiFont.GetDescent(fs)) / 2;
            DrawString(emojiFont, new Vector2(-s, y), Emoji[k], HorizontalAlignment.Center, 2 * s, fs);
        }
        DrawSetTransform(shakeOff);
    }

    Vector2 Tile(Dir dir, float d) => new Vector2(BX, BY) + Dirs[(int)dir] * d * T;

    Font Weight(int w)                                              // variable font
    {
        if (!weights.TryGetValue(w, out var f))
            weights[w] = f = new FontVariation
            {
                BaseFont = font,
                VariationOpentype = new Godot.Collections.Dictionary { { TextServerManager.GetPrimaryInterface().NameToTag("wght"), w } },
            };
        return f;
    }

    // x is the text's center, left edge or right edge (per align); baseline at y
    void Text(string s, float x, float y, float size, int weight, Color color, HorizontalAlignment align = HorizontalAlignment.Center) =>
        DrawString(Weight(weight), new Vector2(align switch { HorizontalAlignment.Left => x, HorizontalAlignment.Right => x - 4000, _ => x - 2000 }, y),
            s, align, align == HorizontalAlignment.Left ? -1 : 4000, (int)size, color);

    float Fit(string s, int weight, float size, float width)
    {
        float w = Weight(weight).GetStringSize(s, HorizontalAlignment.Left, -1, (int)size).X;
        return w > width ? size * width / w : size;
    }

    // multiplier pips, the first at `at` (top-left), the rest one `step` apart; same look as the GET READY dots
    void PipRow(Vector2 at, Vector2 step, float s)
    {
        for (int i = 0; i < PipCount; i++)
        {
            var r = new Rect2(at + step * i, s, s);
            if (i < Pips) DrawRect(r, C.Hero); else DrawRect(r.Grow(-U), C.Hero, false, 2 * U);
        }
    }

    void Box(Rect2 r, Color fill, float border)                     // CSS-style border, drawn inside the rect
    {
        DrawRect(r, fill);
        DrawRect(r.Grow(-border / 2), C.Line, false, border);
    }

    // full = filled head; raise lifts the right foot (0..1), or the left one when negative
    void Stick(Vector2 c, float s, Color color, float lean = 0, bool full = false, float raise = 0)
    {
        float lw = Math.Max(2 * U, s * 0.08f);
        void Limb(Vector2 from, Vector2 to)                          // round caps: Godot lines only have square ends
        {
            DrawLine(c + from, c + to, color, lw, true);
            DrawCircle(c + from, lw / 2, color, true, -1, true);
            DrawCircle(c + to, lw / 2, color, true, -1, true);
        }
        if (full) DrawCircle(c + new Vector2(lean, -s * 0.28f), s * 0.12f + lw / 2, color, true, -1, true);
        else DrawArc(c + new Vector2(lean, -s * 0.28f), s * 0.12f, 0, Mathf.Tau, 24, color, lw, true);
        Limb(new(lean, -s * 0.16f), new(0, s * 0.12f));
        Limb(new(-s * 0.2f, -s * 0.05f), new(s * 0.2f + lean, -s * 0.05f));
        float l = Math.Max(0, -raise), r = Math.Max(0, raise);
        Limb(new(0, s * 0.12f), new(-s * (0.14f + l * 0.08f), s * (0.34f - l * 0.16f)));
        Limb(new(0, s * 0.12f), new(s * (0.14f + r * 0.08f), s * (0.34f - r * 0.16f)));
    }

    void Heart(Vector2 c, float s, bool full)
    {
        static Vector2 Bez(Vector2 a, Vector2 b, Vector2 d, Vector2 e, float t) =>
            a * (1 - t) * (1 - t) * (1 - t) + b * 3 * (1 - t) * (1 - t) * t + d * 3 * (1 - t) * t * t + e * t * t * t;
        Vector2 P(float x, float y) => c + new Vector2(x, y) * s;
        var pts = new List<Vector2>();
        for (int i = 0; i <= 16; i++) pts.Add(Bez(P(0, .36f), P(-.62f, -.04f), P(-.32f, -.56f), P(0, -.2f), i / 16f));
        for (int i = 1; i <= 16; i++) pts.Add(Bez(P(0, -.2f), P(.32f, -.56f), P(.62f, -.04f), P(0, .36f), i / 16f));
        if (full) DrawColoredPolygon(pts.ToArray(), C.Enemy);
        else { pts.Add(pts[0]); DrawPolyline(pts.ToArray(), C.Muted, 3 * U, true); }
    }

    public override void _Draw()
    {
        if (T <= 0) return;                                          // first frame draws before _Process has measured the screen
        double wall = Wall;
        bool fancy = opt["fancy"];
        var bg = LapBg(OnTitle ? startLap : lap);
        if (!OnTitle && lap > 0 && now < lapT + 60 / bpm) bg = LapBg(lap - 1).Lerp(bg, (float)Math.Max(0, (now - lapT) * bpm / 60));   // one-beat fade
        DrawRect(new Rect2(0, 0, W, H), bg);
        shakeOff = Vector2.Zero;
        if (shake > 0)
        {
            shakeOff = new Vector2((float)GD.RandRange(-0.5, 0.5), (float)GD.RandRange(-0.5, 0.5)) * (float)shake;
            shake *= 0.85; if (shake < 0.5) shake = 0;
        }
        DrawSetTransform(shakeOff);

        // the board thumps on game beats, and on count beats during GET READY
        double pt = state is State.Play or State.Title ? lastT : state == State.Ready && CountDots > 0 ? countT + (CountDots - 1) * countSpb : double.NaN;
        float pulse = opt["pulse"] && !double.IsNaN(pt) ? (float)Math.Max(0, 1 - (now - pt) * 6) : 0;

        void Cell(Vector2 c, bool hl)
        {
            var r = new Rect2(c - new Vector2(T, T) / 2, T, T);
            if (fancy)
            {
                DrawTextureRect(bricks, r, false);
                if (hl) DrawRect(r, new Color(1, 214 / 255f, 90 / 255f, 0.5f));
            }
            else DrawRect(r, hl ? C.Warn : C.Tile);
            DrawRect(r, C.Line, false, (3 + pulse) * U);
        }
        Cell(new Vector2(BX, BY), false);
        foreach (Dir dir in Enum.GetValues<Dir>())
            for (int d = 1; d <= Arm; d++) Cell(Tile(dir, d), d == 1 && (enemies.Any(e => e.Dir == dir && e.D == 1) || hold != null && holdDir == dir));

        Vector2 EnemyAt(Enemy e)
        {
            float k = (float)Math.Clamp((now - e.T) / Math.Min(0.12, 24 / bpm), 0, 1);
            return Tile(e.Dir, Mathf.Lerp(e.From, e.D, k)) - new Vector2(0, Mathf.Sin(k * Mathf.Pi) * T * (e.Slow ? 0.1f : 0.25f));
        }
        // strings: a wide see-through band between the dudes, cut at the board's edge while the back one waits outside,
        // and from the hero while held
        Vector2 Hand(Enemy e) => e.D > Arm ? Tile(e.Dir, Arm + 0.5f) : EnemyAt(e);
        var band = C.Str with { A = 0.4f };
        foreach (var e in enemies.Where(e => e.Back != null)) DrawLine(Hand(e), Hand(e.Back), band, T * 0.4f);
        if (hold != null) DrawLine(Tile(holdDir, 0.35f), Hand(hold), band, T * 0.4f);
        foreach (var e in enemies)
        {
            if (e.D > Arm) continue;
            var pos = EnemyAt(e);
            if (e.Slow)
            {
                // lifts a foot on the beat it skips, then steps on the next; feet take turns
                float lift = lastB == e.Next - 1 ? (float)Math.Clamp((now - lastT) / 0.08, 0, 1) : 0;
                if (fancy) Sprite("enemy", pos, T * 1.25f); else Stick(pos, T * 1.25f, C.Slow, 0, true, e.D % 2 == 0 ? lift : -lift);
            }
            else if (fancy) Sprite("enemy", pos, T * 0.9f);
            else Stick(pos, T * 0.9f, e.Back != null || e.Front != null ? C.Str : C.Enemy);
        }
        fx.RemoveAll(f => wall - f.T >= 0.25);
        foreach (var f in fx)
        {
            float a = 1 - (float)(wall - f.T) / 0.25f;
            var at = Tile(f.Dir, 1);
            if (f.Poof)
            {
                var col = C.Enemy with { A = a };
                for (int i = 0; i < 8; i++)
                {
                    float r = (1 - a) * T * 0.7f;
                    DrawRect(new Rect2(at.X + Mathf.Cos(i) * r - 3 * U, at.Y + Mathf.Sin(i * 1.7f) * r - 3 * U, 6 * U, 6 * U), col);
                }
            }
            else
            {
                var v = Dirs[(int)f.Dir];
                float ang = v.Angle();
                DrawArc(new Vector2(BX, BY) + v * T * 0.55f, T * 0.45f, ang - 1, ang + 1, 16, (f.Hit ? C.Enemy : C.Muted) with { A = a }, 6 * U, true);
            }
        }
        var last = fx.LastOrDefault(f => !f.Poof);
        var heroAt = new Vector2(BX, BY + pulse * 3 * U);
        float heroSize = T * (0.9f + pulse * 0.08f);
        if (fancy)                                                   // pose follows the swing; right = mirrored left
            Sprite(last == null ? "hero-iddle" : last.Dir == Dir.Right ? "hero-left" : "hero-" + last.Dir.ToString().ToLower(), heroAt, heroSize, last?.Dir == Dir.Right);
        else Stick(heroAt, heroSize, C.Hero, last != null ? Dirs[(int)last.Dir].X * T * 0.12f : 0);
        DrawSetTransform(Vector2.Zero);

        float top = BY - 4.5f * T, bottom = BY + 4.5f * T;
        // one red heart pulses per beat, walking through the hearts still left
        int beatNo = state == State.Ready ? CountDots - 1 : lastB;
        int pulsing = lives > 0 && beatNo >= 0 ? beatNo % lives : -1;
        void Hearts(float x, float y, float s, float gap)
        {
            for (int i = 0; i < 4; i++)
                Heart(new Vector2(x + (i - 1.5f) * gap, y), s * (i == pulsing ? 1 + pulse * 0.25f : 1), i < lives);
        }
        string sc = score.ToString(), mult = $"×{Mult}";
        if (OnTitle)
        {
            var l = TitleLayout();
            const string hint = "Swipe to hit enemies next to you";
            if (l.Below)
            {
                Text("CROSSBEAT", CX, top - T * 1.25f, T * 0.85f, 700, C.Line);
                Text(hint, CX, top - T * 0.5f, T * 0.36f, 500, C.Line);
            }
            else
            {
                Text("CROSSBEAT", l.X, CY - T * 1.9f, Fit("CROSSBEAT", 700, T * 0.85f, l.Wd), 700, C.Line);
                Text(hint, l.X, CY - T * 1.2f, Fit(hint, 500, T * 0.36f, l.Wd), 500, C.Line);
            }
            var play = PlayRect;
            Box(play, C.Hero, 3 * U);
            Text("PLAY", play.GetCenter().X, play.GetCenter().Y + T * 0.14f, T * 0.4f, 700, C.Tile);
            if (best > 0) Text($"Best {best}", l.X, l.Best, T * 0.32f, 500, C.Line);
            if (unlocked > 0)
            {
                var (box, redo, note, nw) = LapPicker();
                float ty = box.GetCenter().Y + T * 0.1f;
                Box(box, C.Tile, 3 * U);
                Text("<", box.Position.X + T * 0.25f, ty, T * 0.3f, 700, C.Line);
                Text(">", box.End.X - T * 0.25f, ty, T * 0.3f, 700, C.Line);
                Text($"Lap {startLap + 1}", box.GetCenter().X, ty - T * 0.01f, T * 0.26f, 600, C.Line);
                Box(redo, C.Tile, 3 * U);
                var rc = redo.GetCenter();                           // back-to-lap-1 arrow, muted when already there
                var col = startLap > 0 ? C.Line : C.Muted;
                float rr = T * 0.14f, ah = T * 0.08f;
                DrawArc(rc, rr, -Mathf.Pi / 2, Mathf.Pi * 1.1f, 24, col, T * 0.05f, true);
                var tip = rc + new Vector2(0, -rr);
                DrawColoredPolygon(new[] { tip + new Vector2(-ah, 0), tip + new Vector2(ah * 0.5f, -ah), tip + new Vector2(ah * 0.5f, ah) }, col);
                const string skip = "Skipping laps won't record a high-score.";
                Text(skip, note.X, note.Y, Fit(skip, 500, T * 0.3f, nw), 500, C.Muted);
            }
        }
        else if (side == 0)                                          // in the corners around the cross
        {
            float lx = BX - 2.5f * T, rx = BX + 2.5f * T, up = BY - 0.5f * T, dn = BY + 0.5f * T, ps = T * 0.24f;
            Text($"{ShownBpm} BPM", lx, dn + T * 0.6f, T * 0.38f, 600, C.Line);
            if (combo > 0) Text(combo.ToString(), rx, up - T * 0.25f, T * 0.6f, 700, C.Line);
            PipRow(new Vector2(BX + 0.62f * T, up - T * 0.35f - ps), new Vector2(0, -T * 0.38f), ps);   // up along the upper arm
            float gx = BX + T;                                       // left edge beside the pips: bigger numbers grow to the right
            Text(mult, gx, BY - 2.15f * T, T * 0.55f, 700, C.Hero, HorizontalAlignment.Left);
            Text(sc, gx, BY - 1.5f * T, T * 0.45f, 700, C.Line, HorizontalAlignment.Left);
            Hearts(rx, dn + T * 0.65f, T * 0.75f, T * 0.95f);
        }
        else                                                         // stacked in the free half
        {
            float w = W / 2 * 0.8f, ps = T * 0.3f, rowW = PipCount * ps + (PipCount - 1) * T * 0.16f;
            Text(sc, HX, BY - T * 1.6f, Fit(sc, 700, T * 1.3f, w), 700, C.Line);
            if (combo > 0) Text(combo.ToString(), HX, BY - T * 0.85f, T * 0.5f, 700, C.Line);
            PipRow(new Vector2(HX - rowW / 2 - T * 0.5f, BY - T * 0.5f), new Vector2(ps + T * 0.16f, 0), ps);
            Text(mult, HX + rowW / 2 - T * 0.3f, BY - T * 0.18f, T * 0.6f, 700, C.Hero, HorizontalAlignment.Left);
            Hearts(HX, BY + T * 0.9f, T * 0.9f, T * 1.15f);
            Text($"{ShownBpm} BPM", HX, BY + T * 2.1f, T * 0.38f, 600, C.Line);
        }

        if (Live || state == State.Title)                            // settings gear, drawn like a board tile
        {
            var r = PauseRect;
            Box(r, C.Tile, 3 * U);
            var c = r.GetCenter();
            for (int i = 0; i < 8; i++)                              // teeth, then the body over them, then the hole
                DrawLine(c, c + Vector2.FromAngle(i * Mathf.Tau / 8) * P * 0.3f, C.Line, P * 0.13f);
            DrawCircle(c, P * 0.22f, C.Line);
            DrawCircle(c, P * 0.09f, C.Tile);
        }
        if (state == State.Title)                                    // high scores: a podium
        {
            var r = ScoresRect;
            Box(r, C.Tile, 3 * U);
            var c = r.GetCenter();
            float u = P * 0.09f, y = c.Y + 2.6f * u;
            DrawRect(new Rect2(c.X - 3 * u, y - 3 * u, 2 * u, 3 * u), C.Line);
            DrawRect(new Rect2(c.X - u, y - 5 * u, 2 * u, 5 * u), C.Line);
            DrawRect(new Rect2(c.X + u, y - 2 * u, 2 * u, 2 * u), C.Line);
        }

        // banners use the empty corner beside the cross, never over enemies
        double since = now - lapT;
        if (since >= 0 && since < 2 && state == State.Play)
        {
            var col = C.Hero with { A = (float)Math.Min(1, 2 - since) };
            Text($"LAP {lap + 1}", BX - T * 2.5f, BY - T * 2.4f, T * 0.6f, 700, col);
        }
        if (state == State.Ready)                                    // GET READY with 4 square count dots
        {
            float s = T * 0.24f, sp = T * 0.14f, x0 = BX - T * 2.5f - (4 * s + 3 * sp) / 2, y = BY - T * 2.15f;
            Text("GET READY", BX - T * 2.5f, BY - T * 2.4f, T * 0.4f, 700, C.Hero);
            for (int i = 0; i < 4; i++)
            {
                var r = new Rect2(x0 + i * (s + sp), y, s, s);
                if (i < CountDots) DrawRect(r, C.Hero); else DrawRect(r.Grow(-U), C.Hero, false, 2 * U);
            }
        }
        if (state == State.Paused)
        {
            var (win, rows, resume) = Menu();
            Box(win, C.Bg, 3 * U);
            Text("SETTINGS", CX, win.Position.Y + 50 * U, 28 * U, 700, C.Line);
            for (int i = 0; i < Options.Length; i++)
            {
                var row = rows[i];
                Text(Options[i].Label, row.Position.X, row.GetCenter().Y + 6 * U, 17 * U, 500, C.Line, HorizontalAlignment.Left);
                var box = new Rect2(row.End.X - 28 * U, row.GetCenter().Y - 14 * U, 28 * U, 28 * U);
                Box(box, C.Tile, 3 * U);
                var c = box.GetCenter();
                if (opt[Options[i].Key])
                    DrawPolyline(new[] { c + new Vector2(-7, 0) * U, c + new Vector2(-2.5f, 4.5f) * U, c + new Vector2(7, -5) * U }, C.Hero, 4 * U);
                if (keyFocus && focus == i) DrawRect(box.Grow(3.5f * U), C.Warn, false, 3 * U);
            }
            for (int c = 0; c < Choices.Length; c++)
            {
                var (k, label, note, values) = Choices[c];
                var row = rows[Options.Length + c];
                var box = ChoiceBox(row);
                float ly = row.GetCenter().Y + (note == null ? 6 : 1) * U;
                Text(label, row.Position.X, ly, 17 * U, 500, C.Line, HorizontalAlignment.Left);
                if (note != null) Text(note, row.Position.X, ly + 14 * U, 11 * U, 500, C.Muted, HorizontalAlignment.Left);
                Box(box, C.Tile, 3 * U);
                Text("<", box.Position.X + 13 * U, box.GetCenter().Y + 6 * U, 17 * U, 700, C.Line);
                Text(">", box.End.X - 13 * U, box.GetCenter().Y + 6 * U, 17 * U, 700, C.Line);
                Text(values[choice[k]], box.GetCenter().X, box.GetCenter().Y + 5 * U, 14 * U, 600, C.Line);
                if (keyFocus && focus == Options.Length + c) DrawRect(box.Grow(3.5f * U), C.Warn, false, 3 * U);
            }
            Text($"Crossbeat by aargon v{ProjectSettings.GetSetting("application/config/version")}", CX, rows[^1].End.Y + 27 * U, 13 * U, 500, C.Muted);
            Text("Made with Godot and <3", CX, rows[^1].End.Y + 45 * U, 13 * U, 500, C.Muted);
            Box(resume, C.Hero, 3 * U);
            Text("CLOSE", CX, resume.GetCenter().Y + 6.5f * U, 18 * U, 700, C.Tile);
            if (keyFocus && focus == MenuRows) DrawRect(resume.Grow(3.5f * U), C.Warn, false, 3 * U);
        }
        var hi = Pal(false).Warn;                                    // the attack-tile color (its bright light-mode shade) on the dark overlays
        if (state == State.Name)
        {
            DrawRect(new Rect2(0, 0, W, H), new Color(0, 0, 0, 0.75f));
            Text("NEW HIGH SCORE", CX, H / 2 - T * 2.2f, T * 0.6f, 700, hi);
            Text(score.ToString(), CX, H / 2 - T * 1.45f, T * 0.45f, 600, Colors.White);
            string n = nameInput.Text;
            for (int i = 0; i < 4; i++)
            {
                var r = new Rect2(NameBoxes.Position.X + i * T * 1.1f, NameBoxes.Position.Y, T * 0.9f, T * 0.9f);
                bool current = nameInput.HasFocus() && i == Math.Min(n.Length, 3);
                DrawRect(r.Grow(-1.5f * U), current ? hi : Colors.White, false, 3 * U);
                if (i < n.Length) Text(n[i].ToString(), r.GetCenter().X, r.GetCenter().Y + T * 0.22f, T * 0.6f, 700, Colors.White);
            }
            Box(SaveRect, n.Length > 0 ? C.Hero : C.Muted, 3 * U);
            Text("SAVE", CX, SaveRect.GetCenter().Y + T * 0.14f, T * 0.4f, 700, C.Tile);
        }
        if (state == State.Over)
        {
            DrawRect(new Rect2(0, 0, W, H), new Color(0, 0, 0, 0.75f));
            float y0 = H / 2 - T * 2.6f;
            Text("GAME OVER", CX, y0, T * 0.6f, 700, Colors.White);
            Text($"Score {score}  ·  Best {best}", CX, y0 + T * 0.65f, T * 0.32f, 500, Colors.White);
            Text($"BPM {endBpm}{LapTag(endLap)}  ·  Best {bestBpm}{LapTag(bestLap)}", CX, y0 + T * 1.1f, T * 0.32f, 500, Colors.White);
            HighScores(y0 + T * 1.9f, newRank, hi);
            Text("Tap to continue", CX, y0 + T * 5.1f, T * 0.32f, 500, Colors.White);
        }
        if (state == State.Scores)
        {
            DrawRect(new Rect2(0, 0, W, H), new Color(0, 0, 0, 0.75f));
            float y0 = H / 2 - T * 1.6f;
            HighScores(y0, -1, hi);
            Text("Tap to close", CX, y0 + T * 3.2f, T * 0.32f, 500, Colors.White);
        }
    }

    void HighScores(float y0, int mark, Color hi)
    {
        Text("HIGH SCORES", CX, y0, T * 0.32f, 700, Colors.White);
        if (board.Count == 0) Text("No scores yet", CX, y0 + T * 0.55f, T * 0.3f, 500, Colors.White);
        for (int i = 0; i < board.Count; i++)
        {
            float y = y0 + T * (0.55f + i * 0.42f);
            var col = i == mark ? hi : Colors.White;
            Text($"{i + 1}.", CX - T * 2.4f, y, T * 0.3f, 500, col, HorizontalAlignment.Right);
            Text(board[i].Name, CX - T * 2.2f, y, T * 0.3f, 600, col, HorizontalAlignment.Left);
            Text(board[i].Score.ToString(), CX + T * 0.6f, y, T * 0.3f, 500, col, HorizontalAlignment.Right);
            if (board[i].Bpm > 0) Text($"at {board[i].Bpm}BPM{LapTag(board[i].Lap)}", CX + T * 0.8f, y, T * 0.3f, 500, col, HorizontalAlignment.Left);
        }
    }
}
