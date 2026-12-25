using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PcSwitch.App.Controls;

/// <summary>
/// Un des deux PC, dessiné. Les carrés sur l'écran représentent les affaires de l'utilisateur : l'ancien PC en est plein,
/// le nouveau se remplit au fil du transfert. Ceux de l'ancien ne disparaissent jamais : on copie, on ne déplace pas.
/// </summary>
public sealed class PcPicture : FrameworkElement
{
    private const double DrawWidth = 120, DrawHeight = 80;
    private const int Columns = 3, Tiles = 6;

    public static readonly DependencyProperty IsNewProperty = Register(nameof(IsNew), false);
    public static readonly DependencyProperty InkProperty = Register<Brush?>(nameof(Ink), null);
    public static readonly DependencyProperty ScreenProperty = Register<Brush?>(nameof(Screen), null);
    public static readonly DependencyProperty ThingsProperty = Register<Brush?>(nameof(Things), null);
    public static readonly DependencyProperty EmptyProperty = Register<Brush?>(nameof(Empty), null);
    private static readonly DependencyProperty ShownFillProperty = Register("ShownFill", 0.0);

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(double), typeof(PcPicture),
        new FrameworkPropertyMetadata(0.0, (d, e) => Motion.Animate((PcPicture)d, ShownFillProperty, (double)e.NewValue, 600)));

    private static DependencyProperty Register<T>(string name, T value) =>
        DependencyProperty.Register(name, typeof(T), typeof(PcPicture), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool IsNew { get => (bool)GetValue(IsNewProperty); set => SetValue(IsNewProperty, value); }

    /// <summary>Part remplie du nouveau PC, de 0 à 1.</summary>
    public double Fill { get => (double)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush? Ink { get => (Brush?)GetValue(InkProperty); set => SetValue(InkProperty, value); }
    public Brush? Screen { get => (Brush?)GetValue(ScreenProperty); set => SetValue(ScreenProperty, value); }
    public Brush? Things { get => (Brush?)GetValue(ThingsProperty); set => SetValue(ThingsProperty, value); }
    public Brush? Empty { get => (Brush?)GetValue(EmptyProperty); set => SetValue(EmptyProperty, value); }

    protected override Size MeasureOverride(Size available)
    {
        double width = double.IsInfinity(available.Width) ? DrawWidth : available.Width;
        double height = double.IsInfinity(available.Height) ? width * DrawHeight / DrawWidth : Math.Min(available.Height, width * DrawHeight / DrawWidth);
        return new Size(height * DrawWidth / DrawHeight, height);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double scale = Math.Min(ActualWidth / DrawWidth, ActualHeight / DrawHeight);
        if (scale <= 0 || Ink is null) return;
        dc.PushTransform(new ScaleTransform(scale, scale));

        // L'ancien : écran presque carré, bords épais, clavier épais. Le nouveau : large et mince.
        Rect lid = IsNew ? new Rect(12, 2, 96, 63) : new Rect(21, 1, 78, 62);
        double bezel = IsNew ? 3.5 : 6.5;
        dc.DrawRoundedRectangle(Ink, null, lid, IsNew ? 6 : 7, IsNew ? 6 : 7);
        Rect screen = Rect.Inflate(lid, -bezel, -bezel);
        dc.DrawRoundedRectangle(Screen, null, screen, 3, 3);
        Rect keyboard = IsNew ? new Rect(3, 69, 114, 6) : new Rect(8, 66, 104, 12);
        dc.DrawRoundedRectangle(Ink, null, keyboard, 3, IsNew ? 3 : 4);

        const double tile = 16, gap = 4;
        double left = screen.X + (screen.Width - (Columns * tile + (Columns - 1) * gap)) / 2;
        double top = screen.Y + (screen.Height - (2 * tile + gap)) / 2;
        double shown = (double)GetValue(ShownFillProperty) * Tiles;
        var outline = new Pen(Empty, 1.6) { DashStyle = new DashStyle([2.2, 1.8], 0) };
        for (int i = 0; i < Tiles; i++)
        {
            var place = new Rect(left + i % Columns * (tile + gap), top + i / Columns * (tile + gap), tile, tile);
            double part = IsNew ? Math.Clamp(shown - i, 0, 1) : 1;
            if (part < 1) dc.DrawRoundedRectangle(null, outline, Rect.Inflate(place, -0.8, -0.8), 3, 3);
            if (part <= 0) continue;
            // Chaque affaire arrive en grandissant légèrement.
            double size = tile * (0.55 + 0.45 * part), inset = (tile - size) / 2;
            dc.PushOpacity(part);
            dc.DrawRoundedRectangle(Things, null, new Rect(place.X + inset, place.Y + inset, size, size), 3, 3);
            dc.Pop();
        }
        dc.Pop();
    }
}
