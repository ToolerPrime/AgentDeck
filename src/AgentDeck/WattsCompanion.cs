using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AgentDeck;

/// <summary>Watts's pictures, read once per window. A part that cannot be read is left out and named in <see cref="Problem"/>.</summary>
internal sealed class WattsArt
{
    private readonly Dictionary<int, BitmapSource> frames = [];
    private BitmapSource? sheet;
    public WattsClips? Clips { get; private set; } // null: no animation, show the still face
    public Dictionary<string, BitmapSource> Orbs { get; } = [];
    public string? Problem { get; private set; }

    internal static string Folder => Path.Combine(AppContext.BaseDirectory, "Jarvis");
    internal static BitmapSource Face => new BitmapImage(new Uri("pack://application:,,,/AgentDeck;component/artwork/watts-face.png"));

    internal static WattsArt Load(string hudFolder)
    {
        var art = new WattsArt();
        var problems = new List<string>();
        void Try(Action read)
        {
            try { read(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or JsonException or NotSupportedException
                or ArgumentException or InvalidOperationException or OverflowException or COMException) { problems.Add(ex.Message); }
        }
        Try(() =>
        {
            var clips = WattsClips.Read(hudFolder);
            var picture = Picture(Path.Combine(hudFolder, "Watts", clips.Sheet));
            if (picture.PixelWidth != clips.Width * clips.Columns || picture.PixelHeight < (clips.Frames + clips.Columns - 1) / clips.Columns * clips.Height)
                throw new InvalidDataException($"{clips.Sheet} is {picture.PixelWidth} by {picture.PixelHeight}, which does not fit its animations.");
            (art.sheet, art.Clips) = (picture, clips);
        });
        foreach (var file in Watts.Orbs) Try(() => art.Orbs[OrbName(file)] = Picture(Path.Combine(hudFolder, "Watts", file)));
        art.Problem = problems.Count == 0 ? null : string.Join(" ", problems);
        return art;
    }

    private static string OrbName(string file) => file["watts-".Length..^".png".Length];

    /// <summary>The three round pictures at toolbar size (32 units, sharp up to 300% scaling), without reading the animation sheet. Throws when one cannot be read.</summary>
    internal static Dictionary<string, BitmapSource> Icons(string hudFolder) => Watts.Orbs.ToDictionary(OrbName, file => Picture(Path.Combine(hudFolder, "Watts", file), 96));

    // Decoded to the end here, so a cut-off file fails now and not while he is on screen. Frozen: loaded off the UI thread.
    private static BitmapSource Picture(string path, int width = 0)
    {
        var image = new BitmapImage();
        using (var file = File.OpenRead(path))
        {
            image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.DecodePixelWidth = width; image.StreamSource = file; image.EndInit();
        }
        image.Freeze();
        return image;
    }

    public BitmapSource Frame(int n)
    {
        if (frames.TryGetValue(n, out var made)) return made;
        var c = Clips!;
        var crop = new CroppedBitmap(sheet!, new Int32Rect(n % c.Columns * c.Width, n / c.Columns * c.Height, c.Width, c.Height));
        crop.Freeze();
        return frames[n] = crop;
    }

    /// <summary>Draws every frame, the orbs and the still face the way the window does. Throws when a picture is missing, broken, blank or has a filled background. For installs and tests.</summary>
    internal static string Check(string hudFolder)
    {
        var art = Load(hudFolder);
        if (art.Problem is not null) throw new InvalidDataException(art.Problem);
        void Drawn(BitmapSource picture, string name)
        {
            const int size = 180;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) dc.DrawImage(picture, new Rect(0, 0, size, size));
            var target = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            var pixels = new byte[size * size * 4];
            target.CopyPixels(pixels, size * 4, 0);
            int Alpha(int x, int y) => pixels[(y * size + x) * 4 + 3];
            if (Alpha(0, 0) > 8 || Alpha(size - 1, 0) > 8) throw new InvalidDataException(name + " has a filled background.");
            if (Alpha(size / 2, size / 2) < 200) throw new InvalidDataException(name + " is blank.");
        }
        foreach (var (name, clip) in art.Clips!.Clips)
            for (var i = 0; i < clip.Count; i++) Drawn(art.Frame(clip.Start + i), $"{name} frame {i + 1}");
        foreach (var (name, orb) in art.Orbs) Drawn(orb, "the " + name + " orb");
        Drawn(Face, "his still face"); // from inside the exe, so only the real program can prove it
        return $"OK: {art.Clips.Clips.Count} animations, {art.Clips.Frames} frames, {art.Orbs.Count} orbs and the still face drawn";
    }
}

/// <summary>
/// Watts on the desktop: a window with nothing in it but him. Windows blends it by pixel, so what is behind shows around his outline and clicks there go through.
/// He never takes the focus. The dashboard (JarvisPanel) is a separate view; he steps aside while it is open, so he is only drawn once.
/// </summary>
internal sealed class WattsCompanion : Window
{
    internal const double Smallest = 96, Normal = 180, Largest = 480;
    private readonly Image picture = new() { Stretch = Stretch.Uniform };
    private readonly DispatcherTimer step = new(DispatcherPriority.Render), hide = new() { Interval = TimeSpan.FromSeconds(6) },
        cover = new() { Interval = TimeSpan.FromSeconds(2) }, click = new() { Interval = TimeSpan.FromMilliseconds(300) }, // long enough to notice a second click
        settle = new() { Interval = TimeSpan.FromMilliseconds(500) }, quiet = new();
    private readonly Popup bubble;
    private readonly TextBlock words = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 250, FontSize = 13, LineHeight = 18 };
    private readonly List<(string Who, string Text)> turns = []; // the call as turns, for Copy and Add to chat
    private WattsArt? art;
    private WattsFilm? film;
    private string clip = "idle";
    private string? shot;
    private double size = Normal;
    private bool gone, covered, compact, held, dragged, asleep;
    private int animations;
    private (int X, int Y)? grab; // from the window's corner to the cursor, in physical pixels
    private NativePoint from;

    internal Action? Talk, Interrupt, Menu, Expand;
    internal Func<bool>? Speaking;
    internal Action<string>? Stated;
    internal Action<string[]>? Dropped;
    internal Func<WattsPlaces>? LoadPlaces; internal Action<WattsPlaces>? SavePlaces; internal Action<double>? SaveSize;
    internal bool Stay;     // stays between turns
    internal bool Summoned; // called up with the button: stays until sent away
    internal bool Bubbles = true;
    internal string Current { get; private set; } = "";
    internal bool Gone => gone; // a late voice or run update must not Show() a closed window
    internal bool Covered => covered;
    internal JarvisPanel? Dashboard { get; private set; }

    public WattsCompanion(string artFolder)
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false; ShowActivated = false; Topmost = true; Focusable = false; AllowDrop = true; UseLayoutRounding = true;
        Width = Height = size; Title = Watts.Name;
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        AutomationProperties.SetName(picture, Watts.Name);
        Content = picture;
        var card = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(12, 8, 12, 9), Child = words };
        card.SetResourceReference(Border.BackgroundProperty, "Panel"); card.SetResourceReference(Border.BorderBrushProperty, "Line");
        words.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Polite);
        bubble = new Popup { Child = card, AllowsTransparency = true, StaysOpen = true, Focusable = false, PlacementTarget = picture, Placement = PlacementMode.Top };
        card.MouseLeftButtonDown += (_, _) => Hush();

        step.Tick += (_, _) => { film?.Next(); Paint(); };
        hide.Tick += (_, _) => Close();
        cover.Tick += (_, _) => CheckCovered();
        click.Tick += (_, _) => { click.Stop(); Talk?.Invoke(); };
        settle.Tick += (_, _) => Settle();
        quiet.Tick += (_, _) => Hush();
        EventHandler moved = (_, _) => Dispatcher.BeginInvoke(Position); // a monitor went away or changed
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += moved;
        // Hidden, he draws nothing: no frame timer and no bubble.
        IsVisibleChanged += (_, _) => { if (!IsVisible) { Hush(); film?.Cut(); } Paint(); };
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            _ = SetWindowLong(handle, -20, GetWindowLong(handle, -20) | 0x80 | 0x08000000); // not in Alt+Tab; a click does not take the focus from what you are working in
            Position();
        };
        Loaded += async (_, _) =>
        {
            cover.Start();
            var loaded = await Task.Run(() => WattsArt.Load(artFolder));
            if (gone) return;
            art = loaded;
            if (art.Clips is not null) { film = new WattsFilm(art.Clips); film.Play(clip, shot); }
            Paint();
            if (art.Problem is null) return;
            App.LogError(new InvalidDataException("Watts's pictures: " + art.Problem));
            Say("Some of my pictures are missing or damaged. Installing AgentDeck again brings them back.", 12);
        };
        Closed += (_, _) =>
        {
            gone = true;
            if (settle.IsEnabled) Settle();
            foreach (var timer in new[] { step, hide, cover, click, settle, quiet }) timer.Stop();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= moved;
            bubble.IsOpen = false;
            Dashboard?.Close();
        };
        MouseLeftButtonDown += Pressed; MouseMove += Dragging; MouseLeftButtonUp += Released;
        LostMouseCapture += (_, _) => grab = null;
        MouseRightButtonUp += (_, e) => { e.Handled = true; Menu?.Invoke(); };
        MouseWheel += (_, e) => { e.Handled = true; Resize(size + e.Delta / 120.0 * 12); };
        DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += (_, e) => { e.Handled = true; if (e.Data.GetData(DataFormats.FileDrop) is string[] files) Dropped?.Invoke(files); };
        State("Standing by");
    }

    // ---- What he shows ----

    private void Paint()
    {
        step.Stop();
        if (gone || art is null || !IsVisible) return;
        AutomationProperties.SetName(picture, Watts.Name + ", " + clip);
        if (compact && art.Orbs.Count == Watts.Orbs.Length) { picture.Source = art.Orbs[Watts.Orb(clip)]; return; }
        if (film is null) { picture.Source = WattsArt.Face; return; }
        var still = !SystemParameters.ClientAreaAnimation; // Windows' "Animation effects" switch
        picture.Source = art.Frame(film.Frame(still));
        if (still || film.Wait is not { } ms) return;
        step.Interval = TimeSpan.FromMilliseconds(ms);
        step.Start();
    }

    internal void Animate(string next, string? once)
    {
        var before = clip;
        (clip, shot) = (next, once);
        Dashboard?.Animate(next, once, ++animations);
        film?.Play(next, IsVisible ? once : null);
        Paint();
        if (next == before) return;
        if (next == "approval") Say("I need your approval. It is waiting in AgentDeck.", 12);
        else if (next == "error" && !bubble.IsOpen) Say("Something went wrong. The details are in AgentDeck.");
    }

    // States: Listening, Thinking, Working, Speaking, Standing by.
    public void State(string name, string? detail = null)
    {
        hide.Stop();
        Current = name;
        Dashboard?.State(name, detail);
        if (name == "Speaking" && !string.IsNullOrWhiteSpace(detail)) Turn(Watts.Name, detail);
        if (name != "Speaking") Stated?.Invoke(name); // speech is counted where the audio plays
        if (detail is not null) Say(detail, name == "Speaking" ? 60 : 0); // a spoken line stays until he is done
        else if (name == "Listening") Say("Listening\u2026", 60);
        else if (bubble.IsOpen) Fade(2);
        if (IsLoaded) Reveal();
    }

    public void Heard(string text)
    {
        Dashboard?.Heard(text);
        if (string.IsNullOrWhiteSpace(text)) return;
        Turn("You", text);
        Say("\u201C" + text.Trim() + "\u201D");
    }

    /// <summary>A line that is not a spoken turn, such as what happened to dropped files.</summary>
    internal void Note(string text) { Dashboard?.Note(text); Say(text); if (hide.IsEnabled) HideSoon(); }

    public void Asleep(bool on) { asleep = on; Dashboard?.Asleep(on); }

    private void Turn(string who, string text)
    {
        turns.Add((who, text.Trim()));
        if (turns.Count > 40) turns.RemoveAt(0);
        Dashboard?.Turns(turns.Count);
    }

    internal string TranscriptText() => string.Join("\n", turns.Select(t => t.Who + ": " + t.Text));

    // ---- The speech bubble ----

    private void Say(string text, double seconds = 0)
    {
        if (!Bubbles || gone || !IsVisible || string.IsNullOrWhiteSpace(text)) return;
        words.Text = Short(text);
        bubble.IsOpen = false; bubble.IsOpen = true; // placed again for the new size
        Fade(seconds > 0 ? seconds : 3 + words.Text.Length * 0.05);
    }

    /// <summary>A bubble is a glance. The full text is in the chat.</summary>
    internal static string Short(string text)
    {
        var one = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (one.Length <= 220) return one;
        var cut = one.LastIndexOf(' ', 219);
        return one[..(cut > 120 ? cut : char.IsHighSurrogate(one[218]) ? 218 : 219)] + "\u2026";
    }

    private void Fade(double seconds) { quiet.Stop(); quiet.Interval = TimeSpan.FromSeconds(seconds); quiet.Start(); }
    private void Hush() { quiet.Stop(); bubble.IsOpen = false; }

    // ---- Coming and going ----

    public void HideSoon() { hide.Stop(); if (!Stay && !Summoned && Dashboard is null && !gone) hide.Start(); }
    internal void Hold() { held = hide.IsEnabled; hide.Stop(); }
    internal void Release() { if (held) HideSoon(); held = false; }

    public void Reveal()
    {
        if (gone || covered) return;
        Window view = Dashboard is { } open ? open : this;
        if (!view.IsVisible) view.Show();
    }

    /// <summary>Out of the way of a click that AgentDeck is about to make. <see cref="Reveal"/> brings him back.</summary>
    internal void StepAside() { if (gone) return; Hide(); Dashboard?.Hide(); }

    // Away while a game, a full screen app or a presentation is up, and back afterwards. His own full screen dashboard does not count.
    internal void CheckCovered()
    {
        if (gone || Dashboard is { FullScreen: true }) return;
        var busy = SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4;
        if (busy == covered) return;
        covered = busy;
        if (busy) StepAside(); else Reveal();
    }

    /// <summary>Hands over to the dashboard, which gets everything said so far, or comes back when it closes.</summary>
    internal void Open(JarvisPanel? panel)
    {
        Dashboard = panel;
        if (gone) return;
        if (panel is null) { Reveal(); if (Current == "Standing by") HideSoon(); return; }
        hide.Stop();
        Hide();
        panel.Asleep(asleep); panel.State(Current); panel.Turns(turns.Count); panel.Animate(clip, null, ++animations);
    }

    // ---- Size and place ----

    internal double Size => size;

    internal void Look(double height, bool orb, bool top, bool bubbles)
    {
        (compact, Bubbles, Topmost) = (orb, bubbles, top);
        if (!bubbles) Hush();
        SetSize(height);
        Paint();
    }

    private void Resize(double height)
    {
        SetSize(height);
        settle.Stop(); settle.Start(); // saved once the wheel rests
    }

    // Grows and shrinks from his feet, so he stays standing where he is.
    private void SetSize(double height)
    {
        size = double.IsFinite(height) ? Math.Clamp(height, Smallest, Largest) : Normal;
        var side = Math.Round(compact ? size * 0.6 : size);
        if (side == Width) return;
        Hush();
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var before)) { Width = Height = side; return; }
        Width = Height = side;
        if (!GetWindowRect(handle, out var now)) return;
        var (x, y) = Watts.Inside(before.Left + (before.Width - now.Width) / 2, before.Bottom - now.Height, now.Width, now.Height, Area(handle));
        Move(handle, x, y);
    }

    private void Settle()
    {
        settle.Stop();
        SaveSize?.Invoke(size);
        SavePlace(snap: false);
    }

    private void SavePlace(bool snap)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var at)) return;
        var monitor = Area(handle);
        var (x, y) = snap ? Watts.Snap(at.Left, at.Top, at.Width, at.Height, monitor) : (at.Left, at.Top);
        if (snap) Move(handle, x, y);
        var places = LoadPlaces?.Invoke() ?? new();
        SavePlaces?.Invoke(new(monitor.Name, new(places.At ?? []) { [monitor.Name] = [x - monitor.X, y - monitor.Y] }));
    }

    // In physical pixels, so monitors with different scaling need no conversion.
    internal void Position()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (gone || handle == IntPtr.Zero) return;
        var monitors = System.Windows.Forms.Screen.AllScreens.OrderByDescending(s => s.Primary).Select(Area).ToArray();
        for (var pass = 0; pass < 2 && monitors.Length > 0 && GetWindowRect(handle, out var at); pass++) // the size changes when the scaling does
        {
            var (_, x, y) = Watts.Place(LoadPlaces?.Invoke(), monitors, at.Width, at.Height);
            Move(handle, x, y);
        }
    }

    private static WattsMonitor Area(IntPtr handle) => Area(System.Windows.Forms.Screen.FromHandle(handle));
    private static WattsMonitor Area(System.Windows.Forms.Screen s) => new(s.DeviceName, s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height);
    private static void Move(IntPtr handle, int x, int y) => _ = SetWindowPos(handle, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010); // no size, z-order or focus change

    // ---- Mouse: click, double-click, drag ----

    private void Pressed(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2) { click.Stop(); grab = null; ReleaseMouseCapture(); Expand?.Invoke(); return; }
        if (!GetCursorPos(out from) || !GetWindowRect(new WindowInteropHelper(this).Handle, out var at)) return;
        dragged = false;
        CaptureMouse();
        grab = (from.X - at.Left, from.Y - at.Top);
    }

    // Moved by hand: Windows' own caption drag shows no movement for a window that never takes the focus.
    private void Dragging(object sender, MouseEventArgs e)
    {
        if (grab is not { } held || !GetCursorPos(out var now)) return;
        if (!dragged && Math.Abs(now.X - from.X) < 5 && Math.Abs(now.Y - from.Y) < 5) return;
        if (!dragged) { dragged = true; Hush(); Hold(); }
        Move(new WindowInteropHelper(this).Handle, now.X - held.X, now.Y - held.Y);
    }

    private void Released(object sender, MouseButtonEventArgs e)
    {
        if (grab is null) return;
        e.Handled = true;
        ReleaseMouseCapture();
        if (dragged) { SavePlace(snap: true); Release(); }
        else if (Speaking?.Invoke() == true) Interrupt?.Invoke(); // at once: no reason to wait for a second click
        else { click.Stop(); click.Start(); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Box { public int Left, Top, Right, Bottom; public readonly int Width => Right - Left; public readonly int Height => Bottom - Top; }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Box rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint at);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
}
