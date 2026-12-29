using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Threading;

namespace AgentDeck;

public partial class MainWindow
{
    internal enum BotState { Idle, Sleeping, Thinking, Working, Replying, Waiting, Done, Attention }
    internal static readonly string[] BotColors = ["Blue", "Orange", "Purple", "Green", "Red", "White"];
    private readonly Dictionary<string, (BotState State, long At)> botResults = [];
    private readonly HashSet<Companion> visibleBots = [];
    private DispatcherTimer? botTimer;

    internal static BotState ResultFace(string status) => status switch
    {
        "Completed" => BotState.Done,
        "Plan ready for review" => BotState.Waiting,
        "Stopped" => BotState.Idle,
        _ => BotState.Attention
    };

    private void FinishBot(string? id, string status)
    {
        if (id is null) return;
        if (status == "Stopped") botResults.Remove(id);
        else botResults[id] = (ResultFace(status), Environment.TickCount64);
    }

    internal static BotState RunFace(int held, long outputUntil, long toolUntil, long now) =>
        held > 0 ? BotState.Waiting : outputUntil > now ? BotState.Replying :
        toolUntil > now ? BotState.Working : BotState.Thinking;

    private BotState CompanionFace(string id, long now, long loaded)
    {
        BotState? active = null;
        foreach (var chat in live.Values)
        {
            if (chat.Session?.AgentId != id || chat.Stop.IsCancellationRequested) continue;
            var face = RunFace(chat.Held, chat.BotOutputUntil, chat.BotToolUntil, now);
            if (active is null || (int)face > (int)active.Value) active = face;
        }
        if (active.HasValue) return active.Value;
        if (!stepSessions.IsEmpty && stepSessions.Any(pair => pair.Value.AgentId == id && pair.Value.Active)) return BotState.Working;
        if (botResults.TryGetValue(id, out var result))
        {
            if (now - result.At < 3000) return result.State;
            loaded = Math.Max(loaded, result.At);
        }
        return now - loaded > 90000 ? BotState.Sleeping : BotState.Idle;
    }

    private void Watch(Companion bot, bool show)
    {
        if (!show)
        {
            visibleBots.Remove(bot);
            if (visibleBots.Count == 0) botTimer?.Stop();
            return;
        }
        visibleBots.Add(bot);
        if (botTimer is null)
        {
            botTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(66) };
            botTimer.Tick += (_, _) =>
            {
                var now = Environment.TickCount64;
                foreach (var item in visibleBots) item.RefreshFace(now);
            };
        }
        botTimer.Start();
        bot.RefreshFace(Environment.TickCount64);
    }

    // Native vector version of the flat companions. Only the drawing moves on a timer.
    private sealed class Companion : FrameworkElement
    {
        private static SolidColorBrush Ink(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }
        private static readonly Brush Navy = Ink("#0B1534"), Gold = Ink("#FFCF29");
        private static readonly Brush[] Shells = [Ink("#2476FF"), Ink("#FF8214"), Ink("#A45AFF"), Ink("#19C785"), Ink("#FF414E"), Brushes.White];
        private readonly MainWindow owner;
        private readonly string id, label;
        private readonly Brush shell;
        private long lastActive = Environment.TickCount64, frame;
        private BotState? state;

        public Companion(MainWindow window, AgentProfile profile, int color, double size)
        {
            owner = window;
            id = profile.Id;
            label = profile.Name + " · " + BotColors[color];
            shell = Shells[color];
            Width = Height = size;
            Loaded += (_, _) => owner.Watch(this, IsVisible);
            Unloaded += (_, _) => owner.Watch(this, false);
            IsVisibleChanged += (_, _) => owner.Watch(this, IsLoaded && IsVisible);
        }

        public void RefreshFace(long now)
        {
            var next = owner.CompanionFace(id, now, lastActive);
            if (next != BotState.Idle && next != BotState.Sleeping) lastActive = now;
            var animate = Motion.On;
            var interval = animate && next is not (BotState.Idle or BotState.Sleeping) ? 66 : 150;
            if (state == next && (!animate && frame == 0 || animate && now - frame < interval)) return;
            if (state != next)
            {
                state = next;
                var description = label + " · " + next;
                ToolTip = description;
                AutomationProperties.SetName(this, description);
            }
            frame = animate ? now : 0;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double t = frame / 1000d;
            double Wave(double rate) => Math.Sin(t * rate);
            var white = Brushes.White;
            var outline = new Pen(Navy, 11);
            void Oval(double x, double y, double a, double b, Brush fill, bool edge = true) =>
                dc.DrawEllipse(fill, edge ? outline : null, new Point(x, y), a, b);
            void Line(Brush ink, double width, double x, double y, double u, double v) =>
                dc.DrawLine(new Pen(ink, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, new Point(x, y), new Point(u, v));
            void Arc(double x, double y, double bow, double radius)
            {
                var curve = new StreamGeometry();
                using (var ctx = curve.Open())
                {
                    ctx.BeginFigure(new Point(x - radius, y), false, false);
                    ctx.QuadraticBezierTo(new Point(x, y + bow), new Point(x + radius, y), true, false);
                }
                dc.DrawGeometry(null, new Pen(white, 13) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, curve);
            }
            dc.PushTransform(new ScaleTransform(ActualWidth / 540, ActualHeight / 540));
            dc.PushTransform(new TranslateTransform(270, 235 + 12 * Wave(2)));
            Oval(0, 158, 81, 62, shell);
            Oval(0, 104, 43, 20, Gold);
            bool happy = state == BotState.Done, thinking = state == BotState.Thinking;
            for (int side = -1; side <= 1; side += 2)
            {
                Line(Gold, 12, side * 19, 145, 0, 160);
                Line(Gold, 12, side * 19, 170, 0, 185);
                if (thinking && side == 1) continue;
                double lift = state == BotState.Working ? 35 * Wave(9) * side : happy ? -45 : 9 * Wave(4 + side);
                dc.PushTransform(new TranslateTransform(side * 142, 161 + lift));
                dc.PushTransform(new RotateTransform(side * (-43 + lift / 2)));
                Oval(0, 0, 42, 24, shell);
                dc.Pop(); dc.Pop();
            }
            dc.PushTransform(new RotateTransform(4 * Wave(1.6) + (thinking ? -9 : state == BotState.Sleeping ? 10 : 0)));
            Line(Navy, 34, -118, -52, -148, -146);
            Line(white, 13, -118, -52, -148, -146);
            Oval(-148, -146, 29, 29, shell);
            Oval(-164, 8, 28, 41, Gold);
            Oval(164, 8, 28, 41, Gold);
            dc.DrawRoundedRectangle(shell, outline, new Rect(-166, -115, 332, 227), 98, 94);
            dc.DrawRoundedRectangle(Navy, null, new Rect(-140, -80, 280, 166), 72, 68);
            if (state == BotState.Replying)
            {
                for (int j = -3; j <= 3; j++)
                {
                    double h = 3 + (3 - Math.Abs(j)) * 16 * (.65 + .35 * Wave(11 + j));
                    Line(white, 16, j * 28, -h, j * 28, h);
                }
            }
            else
            {
                for (int x = -57; x <= 57; x += 114)
                {
                    if (happy) Arc(x, 3, -55, 26);
                    else if (state == BotState.Sleeping) Arc(x, -5, 32, 27);
                    else Oval(x + (thinking ? 12 : 0), thinking ? -18 : -6, 21,
                        frame != 0 && frame % 3900 < 155 ? 4 : state == BotState.Waiting ? 41 : 31, white, false);
                }
                if (state == BotState.Attention) Arc(0, 52, -28, 21);
                else if (state is BotState.Sleeping or BotState.Waiting) Oval(0, 44, 10, 12 + 3 * Wave(4), white, false);
                else if (happy) Oval(0, 42, 22, 19, white, false);
                else Arc(0, 34, 15, 14);
            }
            dc.Pop();
            if (thinking)
            {
                Oval(94, 110, 42, 27, shell);
                for (int j = 0; j < 3; j++) Oval(129 + j * 26, -135 - 8 * Wave(5 + j), 9, 9, shell, false);
            }
            if (state is BotState.Waiting or BotState.Attention)
            {
                Line(Gold, 15, 165, -150, 155, -113);
                Oval(150, -91, 9, 9, Gold, false);
            }
            dc.Pop(); dc.Pop();
        }
    }
}
