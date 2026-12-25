using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PcSwitch.App.Controls;

/// <summary>Animations discrètes, supprimées si l'utilisateur les a désactivées dans Windows.</summary>
public static class Motion
{
    private static readonly IEasingFunction Ease = Freeze(new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 });

    /// <summary>Réservé aux captures d'écran : fige tout.</summary>
    internal static bool ForceStill { get; set; }

    public static bool IsEnabled => !ForceStill && SystemParameters.ClientAreaAnimation;

    private static T Freeze<T>(T item) where T : Freezable
    {
        item.Freeze();
        return item;
    }

    public static void Animate(UIElement element, DependencyProperty property, double to, int milliseconds)
    {
        if (!IsEnabled)
        {
            element.BeginAnimation(property, null);
            element.SetValue(property, to);
            return;
        }
        element.BeginAnimation(property, Freeze(new DoubleAnimation(to, TimeSpan.FromMilliseconds(milliseconds)) { EasingFunction = Ease }));
    }
}

/// <summary>Affiche une page à la fois ; la nouvelle glisse légèrement en apparaissant.</summary>
public sealed class PageHost : ContentControl
{
    private readonly TranslateTransform _shift = new();

    public PageHost()
    {
        Focusable = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        RenderTransform = _shift;
    }

    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (oldContent is null || newContent is null || !Motion.IsEnabled) return;
        Opacity = 0.35;
        BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(180)));
        _shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 } });
    }
}

/// <summary>Petites propriétés ajoutées aux contrôles ordinaires.</summary>
public static class Ui
{
    /// <summary>Icône à gauche du texte d'un bouton.</summary>
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached("Icon", typeof(string), typeof(Ui));

    /// <summary>Hauteur atteinte en douceur quand elle change.</summary>
    public static readonly DependencyProperty HeightProperty = DependencyProperty.RegisterAttached("Height", typeof(double), typeof(Ui), new PropertyMetadata(double.NaN, OnHeight));

    /// <summary>Reçoit le clavier dès que la page s'affiche.</summary>
    public static readonly DependencyProperty TakesFocusProperty = DependencyProperty.RegisterAttached("TakesFocus", typeof(bool), typeof(Ui), new PropertyMetadata(false, OnTakesFocus));

    /// <summary>Message qui répond à un clic : quand il apparaît, la page défile s'il le faut pour qu'on le voie.</summary>
    public static readonly DependencyProperty ShowsItselfProperty = DependencyProperty.RegisterAttached("ShowsItself", typeof(bool), typeof(Ui), new PropertyMetadata(false, OnShowsItself));

    /// <summary>Fenêtre peu haute (petit portable) : les pages se resserrent. Se transmet à tous les éléments de la fenêtre.</summary>
    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.RegisterAttached("IsCompact", typeof(bool), typeof(Ui),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetIsCompact(DependencyObject d) => (bool)d.GetValue(IsCompactProperty);
    public static void SetIsCompact(DependencyObject d, bool value) => d.SetValue(IsCompactProperty, value);
    public static string? GetIcon(DependencyObject d) => (string?)d.GetValue(IconProperty);
    public static void SetIcon(DependencyObject d, string? value) => d.SetValue(IconProperty, value);
    public static double GetHeight(DependencyObject d) => (double)d.GetValue(HeightProperty);
    public static void SetHeight(DependencyObject d, double value) => d.SetValue(HeightProperty, value);
    public static bool GetTakesFocus(DependencyObject d) => (bool)d.GetValue(TakesFocusProperty);
    public static void SetTakesFocus(DependencyObject d, bool value) => d.SetValue(TakesFocusProperty, value);

    public static bool GetShowsItself(DependencyObject d) => (bool)d.GetValue(ShowsItselfProperty);
    public static void SetShowsItself(DependencyObject d, bool value) => d.SetValue(ShowsItselfProperty, value);

    private static void OnShowsItself(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element || e.NewValue is not true) return;
        // Après la mise en page : l'élément n'a pas encore de place au moment où il devient visible.
        element.IsVisibleChanged += (_, change) =>
        {
            if (change.NewValue is true) element.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => element.BringIntoView());
        };
    }

    private static void OnHeight(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var element = (FrameworkElement)d;
        if (double.IsNaN((double)e.OldValue) || double.IsNaN(element.Height)) element.Height = (double)e.NewValue;
        else Motion.Animate(element, FrameworkElement.HeightProperty, (double)e.NewValue, 260);
    }

    private static void OnTakesFocus(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element || e.NewValue is not true) return;
        if (element.IsLoaded) Focus();
        else element.Loaded += (_, _) => Focus();

        void Focus() => element.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (GetTakesFocus(element)) System.Windows.Input.Keyboard.Focus(element);
        });
    }
}
