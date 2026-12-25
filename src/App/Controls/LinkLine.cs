using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using PcSwitch.App.ViewModels;

namespace PcSwitch.App.Controls;

/// <summary>
/// Le fil entre les deux PC. Pointillé tant qu'ils se cherchent, plein une fois reliés, rompu si la liaison tombe.
/// Pendant le transfert il devient la barre de progression, et de petits carrés le parcourent.
/// </summary>
public sealed class LinkLine : FrameworkElement
{
    private const int Travellers = 3;

    public static readonly DependencyProperty ThicknessProperty = Register(nameof(Thickness), 4.0);
    public static readonly DependencyProperty TrackProperty = Register<Brush?>(nameof(Track), null);
    public static readonly DependencyProperty AccentProperty = Register<Brush?>(nameof(Accent), null);
    public static readonly DependencyProperty ThingsProperty = Register<Brush?>(nameof(Things), null);
    public static readonly DependencyProperty HaloProperty = Register<Brush?>(nameof(Halo), null);
    public static readonly DependencyProperty LostProperty = Register<Brush?>(nameof(Lost), null);
    public static readonly DependencyProperty DoneProperty = Register<Brush?>(nameof(Done), null);
    private static readonly DependencyProperty ShownFractionProperty = Register("ShownFraction", 0.0);
    private static readonly DependencyProperty PhaseProperty = Register("Phase", 0.0);

    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(nameof(Fraction), typeof(double), typeof(LinkLine),
        new FrameworkPropertyMetadata(0.0, (d, e) => Motion.Animate((LinkLine)d, ShownFractionProperty, (double)e.NewValue, 600)));

    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(nameof(State), typeof(LinkState), typeof(LinkLine),
        new FrameworkPropertyMetadata(LinkState.None, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((LinkLine)d).UpdateMotion()));

    public static readonly DependencyProperty IsMovingProperty = DependencyProperty.Register(nameof(IsMoving), typeof(bool), typeof(LinkLine),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((LinkLine)d).UpdateMotion()));

    /// <summary>Barre de progression (transfert), ou simple trait de liaison.</summary>
    public static readonly DependencyProperty IsBarProperty = Register(nameof(IsBar), false);

    private bool _isRunning;

    private static DependencyProperty Register<T>(string name, T value) =>
        DependencyProperty.Register(name, typeof(T), typeof(LinkLine), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    public LinkLine() => IsVisibleChanged += (_, _) => UpdateMotion();

    public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public Brush? Accent { get => (Brush?)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    public Brush? Things { get => (Brush?)GetValue(ThingsProperty); set => SetValue(ThingsProperty, value); }

    /// <summary>Contour des carrés : les détache de la barre, quelle que soit sa couleur.</summary>
    public Brush? Halo { get => (Brush?)GetValue(HaloProperty); set => SetValue(HaloProperty, value); }
    public Brush? Lost { get => (Brush?)GetValue(LostProperty); set => SetValue(LostProperty, value); }
    public Brush? Done { get => (Brush?)GetValue(DoneProperty); set => SetValue(DoneProperty, value); }
    public double Fraction { get => (double)GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public LinkState State { get => (LinkState)GetValue(StateProperty); set => SetValue(StateProperty, value); }
    public bool IsMoving { get => (bool)GetValue(IsMovingProperty); set => SetValue(IsMovingProperty, value); }
    public bool IsBar { get => (bool)GetValue(IsBarProperty); set => SetValue(IsBarProperty, value); }

    private void UpdateMotion()
    {
        bool run = IsVisible && Motion.IsEnabled && (IsMoving || State == LinkState.Waiting);
        if (run == _isRunning) return;
        _isRunning = run;
        if (!run)
        {
            BeginAnimation(PhaseProperty, null);
            return;
        }
        var loop = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(6)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(loop, 24); // Le transfert dure des heures : inutile de fatiguer la machine.
        BeginAnimation(PhaseProperty, loop);
    }

    protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 0 : available.Width, Math.Max(Thickness, 12));

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, t = Thickness, y = ActualHeight / 2;
        if (width < 4 || Track is null) return;
        double phase = (double)GetValue(PhaseProperty);

        if (State is LinkState.None or LinkState.Waiting)
        {
            const double step = 14;
            double dot = Math.Min(t, 5) / 2 + 0.5;
            // Six pas par boucle : le retour au début est invisible.
            for (double x = dot + phase * 6 * step % step; x < width - dot; x += step) dc.DrawEllipse(Track, null, new Point(x, y), dot, dot);
            return;
        }
        if (State == LinkState.Lost && !IsBar)
        {
            double gap = Math.Min(width * 0.25, 36), end = (width - gap) / 2;
            Bar(dc, Lost, 0, end, y, t);
            Bar(dc, Lost, width - end, end, y, t);
            return;
        }
        if (!IsBar)
        {
            Bar(dc, State == LinkState.Done ? Done : Accent, 0, width, y, t);
            return;
        }

        Bar(dc, Track, 0, width, y, t);
        double filled = Math.Clamp((double)GetValue(ShownFractionProperty), 0, 1) * width;
        if (filled > 0) Bar(dc, State == LinkState.Done ? Done : State == LinkState.Lost ? Lost : Accent, 0, Math.Max(filled, t), y, t);
        if (!IsMoving || !Motion.IsEnabled) return;
        double size = t * 0.5;
        for (int i = 0; i < Travellers; i++)
        {
            double at = (phase + (double)i / Travellers) % 1;
            double x = t / 2 + at * (width - t);
            // Apparaît au départ, s'efface à l'arrivée.
            dc.PushOpacity(Math.Clamp(Math.Min(at, 1 - at) * 12, 0, 1));
            var square = new Rect(x - size / 2, y - size / 2, size, size);
            dc.DrawRoundedRectangle(Halo, null, Rect.Inflate(square, 2, 2), size * 0.22 + 2, size * 0.22 + 2);
            dc.DrawRoundedRectangle(Things, null, square, size * 0.22, size * 0.22);
            dc.Pop();
        }
    }

    private static void Bar(DrawingContext dc, Brush? brush, double x, double width, double y, double t) =>
        dc.DrawRoundedRectangle(brush, null, new Rect(x, y - t / 2, Math.Max(width, 0), t), t / 2, t / 2);
}
