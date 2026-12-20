using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace QuotaMonitor.Desktop;

/// <summary>
/// Lightweight, click-through WPF Canvas confetti & ribbon cannon overlay rendered on top of the widget.
/// Simulates dual party-popper blasts with 3D-style tumbling ribbons, air drag, and fluttering descent.
/// Runs its 60fps animation timer only while ribbons are alive, returning to 0% CPU when idle.
/// </summary>
public sealed class FireworksOverlay : IDisposable
{
    private static readonly SolidColorBrush[] Palette =
    {
        Freeze(Color.FromRgb(0xEF, 0x44, 0x44)), // Festive Red
        Freeze(Color.FromRgb(0xF9, 0x73, 0x16)), // Tangerine
        Freeze(Color.FromRgb(0xFB, 0xBF, 0x24)), // Bright Gold
        Freeze(Color.FromRgb(0x10, 0xB9, 0x81)), // Emerald
        Freeze(Color.FromRgb(0x0E, 0xA5, 0xE9)), // Sky Blue
        Freeze(Color.FromRgb(0x63, 0x66, 0xF1)), // Indigo
        Freeze(Color.FromRgb(0xEC, 0x48, 0x99)), // Hot Pink
        Freeze(Color.FromRgb(0xA8, 0x55, 0xF7))  // Vivid Purple
    };

    private sealed class ConfettiPiece
    {
        public required Shape Visual;
        public required RotateTransform Rotate;
        public required ScaleTransform Flip;
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Width;
        public double Height;
        public double Angle;
        public double AngularVelocity;
        public double FlipPhase;
        public double FlipSpeed;
        public double SwayPhase;
        public double SwaySpeed;
        public double SwayAmplitude;
        public double Age;
        public double Lifetime;
    }

    private sealed class PendingVolley
    {
        public double DelayRemaining;
        public double OriginNormX;
        public double OriginNormY;
        public double AimAngleDeg;
        public int Count;
    }

    private readonly Canvas _canvas;
    private readonly DispatcherTimer _timer;
    private readonly Random _rng = new();
    private readonly List<ConfettiPiece> _pieces = new();
    private readonly List<PendingVolley> _pendingVolleys = new();
    private DateTime _lastTickUtc;

    public FireworksOverlay(Canvas canvas)
    {
        _canvas = canvas;
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _timer.Tick += OnTick;
    }

    public void LaunchCelebration()
    {
        // Dual corner confetti cannons firing inward/upward + second follow-up volley.
        _pendingVolleys.Add(new PendingVolley { DelayRemaining = 0.00, OriginNormX = 0.06, OriginNormY = 0.96, AimAngleDeg = -62, Count = 34 });
        _pendingVolleys.Add(new PendingVolley { DelayRemaining = 0.06, OriginNormX = 0.94, OriginNormY = 0.96, AimAngleDeg = -118, Count = 34 });
        _pendingVolleys.Add(new PendingVolley { DelayRemaining = 0.38, OriginNormX = 0.50, OriginNormY = 1.00, AimAngleDeg = -90, Count = 28 });

        if (!_timer.IsEnabled)
        {
            _lastTickUtc = DateTime.UtcNow;
            _timer.Start();
        }
    }

    private void SpawnVolley(double ox, double oy, double aimAngleDeg, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var brush = Palette[_rng.Next(Palette.Length)];

            // Mix of elongated ribbons (70%) and smaller festive confetti squares/dots (30%).
            var isRibbon = _rng.NextDouble() < 0.72;
            var w = isRibbon ? (3.2 + _rng.NextDouble() * 2.6) : (4.5 + _rng.NextDouble() * 2.5);
            var h = isRibbon ? (9.5 + _rng.NextDouble() * 7.5) : w;

            Shape visual = new Rectangle
            {
                Width = w,
                Height = h,
                RadiusX = isRibbon ? 1.4 : 1.0,
                RadiusY = isRibbon ? 1.4 : 1.0,
                Fill = brush,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };

            var flip = new ScaleTransform(1.0, 1.0);
            var rotate = new RotateTransform(0.0);
            var group = new TransformGroup();
            group.Children.Add(flip);
            group.Children.Add(rotate);
            visual.RenderTransform = group;

            var spreadDeg = (_rng.NextDouble() - 0.5) * 44.0;
            var angleRad = (aimAngleDeg + spreadDeg) * Math.PI / 180.0;
            var speed = 260.0 + _rng.NextDouble() * 260.0;

            Canvas.SetLeft(visual, ox - w / 2.0);
            Canvas.SetTop(visual, oy - h / 2.0);
            _canvas.Children.Add(visual);

            _pieces.Add(new ConfettiPiece
            {
                Visual = visual,
                Rotate = rotate,
                Flip = flip,
                X = ox,
                Y = oy,
                Vx = Math.Cos(angleRad) * speed,
                Vy = Math.Sin(angleRad) * speed,
                Width = w,
                Height = h,
                Angle = _rng.NextDouble() * 360.0,
                AngularVelocity = (_rng.NextDouble() - 0.5) * 420.0,
                FlipPhase = _rng.NextDouble() * Math.PI * 2.0,
                FlipSpeed = 6.0 + _rng.NextDouble() * 8.0,
                SwayPhase = _rng.NextDouble() * Math.PI * 2.0,
                SwaySpeed = 3.5 + _rng.NextDouble() * 3.5,
                SwayAmplitude = 22.0 + _rng.NextDouble() * 28.0,
                Age = 0,
                Lifetime = 1.9 + _rng.NextDouble() * 1.0
            });
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastTickUtc).TotalSeconds, 0.004, 0.05);
        _lastTickUtc = now;

        var width = _canvas.ActualWidth > 10 ? _canvas.ActualWidth : 292;
        var height = _canvas.ActualHeight > 10 ? _canvas.ActualHeight : 280;

        for (var i = _pendingVolleys.Count - 1; i >= 0; i--)
        {
            var v = _pendingVolleys[i];
            v.DelayRemaining -= dt;
            if (v.DelayRemaining <= 0)
            {
                _pendingVolleys.RemoveAt(i);
                SpawnVolley(v.OriginNormX * width, v.OriginNormY * height, v.AimAngleDeg, v.Count);
            }
        }

        // Paper confetti experiences strong air drag right after launch, then flutters down gently.
        const double gravity = 220.0;
        var airDragX = Math.Pow(0.18, dt);
        var airDragY = Math.Pow(0.32, dt);

        for (var i = _pieces.Count - 1; i >= 0; i--)
        {
            var p = _pieces[i];
            p.Age += dt;
            if (p.Age >= p.Lifetime || p.Y > height + 24)
            {
                _canvas.Children.Remove(p.Visual);
                _pieces.RemoveAt(i);
                continue;
            }

            p.Vx *= airDragX;
            p.Vy = p.Vy * airDragY + gravity * dt;

            // Gentle paper-flutter horizontal sway once upward blast slows.
            var flutterFactor = Math.Min(1.0, p.Age / 0.45);
            var swayVx = Math.Sin(p.Age * p.SwaySpeed + p.SwayPhase) * p.SwayAmplitude * flutterFactor;

            p.X += (p.Vx + swayVx) * dt;
            p.Y += p.Vy * dt;

            p.Angle += p.AngularVelocity * dt;
            p.Rotate.Angle = p.Angle;

            // 3D tumbling ribbon illusion via horizontal foreshortening.
            var flipCos = Math.Cos(p.Age * p.FlipSpeed + p.FlipPhase);
            p.Flip.ScaleX = Math.CopySign(Math.Max(0.18, Math.Abs(flipCos)), flipCos);

            // Smooth fade-out in the final 30% of lifetime.
            var t = p.Age / p.Lifetime;
            p.Visual.Opacity = t > 0.70 ? Math.Max(0.0, 1.0 - (t - 0.70) / 0.30) : 1.0;

            Canvas.SetLeft(p.Visual, p.X - p.Width / 2.0);
            Canvas.SetTop(p.Visual, p.Y - p.Height / 2.0);
        }

        if (_pendingVolleys.Count == 0 && _pieces.Count == 0)
        {
            _timer.Stop();
            _canvas.Children.Clear();
        }
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= OnTick;
        _pendingVolleys.Clear();
        _pieces.Clear();
        _canvas.Children.Clear();
    }
}
