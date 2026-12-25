using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using PcSwitch.Core;
using PcSwitch.Network;

namespace PcSwitch.App.Controls;

/// <summary>Mise en page commune : titre, explication, contenu qui défile, et boutons toujours visibles en bas.</summary>
public sealed class PageFrame : ContentControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(PageFrame), new FrameworkPropertyMetadata(""));
    public static readonly DependencyProperty LeadProperty = DependencyProperty.Register(nameof(Lead), typeof(string), typeof(PageFrame));
    public static readonly DependencyProperty FooterProperty = DependencyProperty.Register(nameof(Footer), typeof(object), typeof(PageFrame));
    public static readonly DependencyProperty ColumnWidthProperty = DependencyProperty.Register(nameof(ColumnWidth), typeof(double), typeof(PageFrame), new PropertyMetadata(880.0));

    static PageFrame()
    {
        FocusableProperty.OverrideMetadata(typeof(PageFrame), new FrameworkPropertyMetadata(false));
        KeyboardNavigation.IsTabStopProperty.OverrideMetadata(typeof(PageFrame), new FrameworkPropertyMetadata(false));
    }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Lead { get => (string?)GetValue(LeadProperty); set => SetValue(LeadProperty, value); }
    public object? Footer { get => GetValue(FooterProperty); set => SetValue(FooterProperty, value); }
    public double ColumnWidth { get => (double)GetValue(ColumnWidthProperty); set => SetValue(ColumnWidthProperty, value); }
}

/// <summary>
/// Texte important : titre d'une page, message, état qui change. À l'intérieur d'un modèle, WPF cache les textes ordinaires
/// aux lecteurs d'écran ; celui-ci reste lisible, et ses changements sont annoncés si « LiveSetting » le demande.
/// </summary>
public sealed class Phrase : TextBlock
{
    static Phrase()
    {
        TextProperty.OverrideMetadata(typeof(Phrase), new FrameworkPropertyMetadata("", (d, _) => ((Phrase)d).Announce()));
    }

    public Phrase()
    {
        Loaded += (_, _) => Announce();
        IsVisibleChanged += (_, _) => Announce();
    }

    private void Announce()
    {
        if (!IsLoaded || !IsVisible || Text.Length == 0 || AutomationProperties.GetLiveSetting(this) == AutomationLiveSetting.Off || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;
        UIElementAutomationPeer.CreatePeerForElement(this)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(Phrase owner) : TextBlockAutomationPeer(owner)
    {
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
    }
}

/// <summary>Icône décorative : dessinée avec la police de Windows, ignorée par les lecteurs d'écran.</summary>
public sealed class Glyph : TextBlock
{
    protected override AutomationPeer? OnCreateAutomationPeer() => null;
}

public enum NoticeKind { Info, Good, Warn, Bad }

/// <summary>Message encadré, avec son icône et éventuellement une action. Sans texte, il ne prend aucune place.</summary>
public sealed class Notice : ContentControl
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(NoticeKind), typeof(Notice));
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(Notice));
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(nameof(Icon), typeof(string), typeof(Notice));

    static Notice()
    {
        FocusableProperty.OverrideMetadata(typeof(Notice), new FrameworkPropertyMetadata(false));
    }

    public NoticeKind Kind { get => (NoticeKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public string? Text { get => (string?)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    /// <summary>Icône à la place de celle du type de message.</summary>
    public string? Icon { get => (string?)GetValue(IconProperty); set => SetValue(IconProperty, value); }
}

/// <summary>
/// Les six cases du code. Sur le nouveau PC elles l'affichent ; sur l'ancien on tape dedans. Mêmes cases des deux côtés,
/// pour que l'œil fasse le lien.
/// </summary>
public sealed class CodeBoxes : Control
{
    private const int Digits = 6;

    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(nameof(Code), typeof(string), typeof(CodeBoxes),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((CodeBoxes)d).Fill()));
    public static readonly DependencyProperty IsReadOnlyProperty = DependencyProperty.Register(nameof(IsReadOnly), typeof(bool), typeof(CodeBoxes));

    private readonly TextBlock?[] _digits = new TextBlock?[Digits];
    private readonly Border?[] _cells = new Border?[Digits];
    private TextBox? _input;

    static CodeBoxes()
    {
        FocusableProperty.OverrideMetadata(typeof(CodeBoxes), new FrameworkPropertyMetadata(false));
    }

    public string Code { get => (string)GetValue(CodeProperty); set => SetValue(CodeProperty, value); }
    public bool IsReadOnly { get => (bool)GetValue(IsReadOnlyProperty); set => SetValue(IsReadOnlyProperty, value); }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        for (int i = 0; i < Digits; i++)
        {
            _digits[i] = GetTemplateChild("PART_Digit" + i) as TextBlock;
            _cells[i] = GetTemplateChild("PART_Cell" + i) as Border;
        }
        _input = GetTemplateChild("PART_Input") as TextBox;
        if (_input is not null)
        {
            _input.TextChanged += OnTyped;
            _input.GotKeyboardFocus += (_, _) => MarkCell();
            _input.LostKeyboardFocus += (_, _) => MarkCell();
            DataObject.AddPastingHandler(_input, OnPaste);
            _input.SelectionChanged += (_, _) => { if (_input.CaretIndex != _input.Text.Length && _input.SelectionLength == 0) _input.CaretIndex = _input.Text.Length; };
        }
        Fill();
    }

    /// <summary>Un code collé avec des espaces (« 482 913 ») est accepté.</summary>
    private void OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is string text) SetCurrentValue(CodeProperty, Clean(text));
        e.CancelCommand();
    }

    private static string Clean(string text) => new([.. text.Where(char.IsAsciiDigit).Take(Digits)]);

    private void OnTyped(object sender, TextChangedEventArgs e)
    {
        string clean = Clean(_input!.Text);
        if (clean != _input.Text)
        {
            _input.Text = clean;
            _input.CaretIndex = clean.Length;
            return;
        }
        if (clean != Code) SetCurrentValue(CodeProperty, clean);
    }

    private void Fill()
    {
        string code = Code ?? "";
        for (int i = 0; i < Digits; i++)
            if (_digits[i] is { } digit) digit.Text = i < code.Length ? code[i].ToString() : "";
        if (_input is not null && _input.Text != code)
        {
            _input.Text = code;
            _input.CaretIndex = code.Length;
        }
        // Lu chiffre par chiffre, et non comme un grand nombre.
        if (IsReadOnly) AutomationProperties.SetName(this, "Code : " + string.Join(' ', code.ToCharArray()));
        MarkCell();
    }

    private void MarkCell()
    {
        bool focused = _input?.IsKeyboardFocused == true;
        int current = Math.Min((Code ?? "").Length, Digits - 1);
        for (int i = 0; i < Digits; i++)
            if (_cells[i] is { } cell) cell.Tag = focused && i == current;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(CodeBoxes owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(CodeBoxes);
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
    }
}

/// <summary>Petites conversions pour l'affichage.</summary>
public static class Show
{
    /// <summary>Visible si la valeur est vraie, non vide ou non nulle.</summary>
    public static readonly IValueConverter When = new Converter(value => IsTrue(value) ? Visibility.Visible : Visibility.Collapsed);
    public static readonly IValueConverter Unless = new Converter(value => IsTrue(value) ? Visibility.Collapsed : Visibility.Visible);
    public static readonly IValueConverter Not = new Converter(value => !IsTrue(value));
    public static readonly IValueConverter Has = new Converter(value => IsTrue(value));
    public static readonly IValueConverter IconOf = new Converter(value => value is RootKind kind ? Icons.Of(kind) : value is LinkKind link ? Icons.Of(link) : "");

    private static bool IsTrue(object? value) => value switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        int i => i != 0,
        System.Collections.ICollection c => c.Count > 0,
        _ => true,
    };

    private sealed class Converter(Func<object?, object> convert) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => convert(value);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

/// <summary>Icônes de la police fournie avec Windows 10 et 11.</summary>
public static class Icons
{
    public const string Info = "\uE946", Good = "\uE73E", Warn = "\uE7BA", Bad = "\uEA39", Cable = "\uE839", WiFi = "\uE701", Shield = "\uEA18", Lock = "\uE72E",
        Pause = "\uE769", Play = "\uE768", Add = "\uE710", Remove = "\uE711", Retry = "\uE72C", Sun = "\uE706", Moon = "\uE708", Folder = "\uE8B7", OpenFolder = "\uE838",
        Save = "\uE78C", Report = "\uE8A5", Down = "\uE70D", Battery = "\uEBA9", Cloud = "\uE753", Time = "\uE823", Next = "\uE76C", Computer = "\uE7F8", Speed = "\uEC48", Software = "\uE71D";

    public static string Of(RootKind kind) => kind switch
    {
        RootKind.Desktop => "\uE7F4",
        RootKind.Documents => "\uE8A5",
        RootKind.Pictures => "\uE8B9",
        RootKind.Videos => "\uE714",
        RootKind.Music => "\uE8D6",
        RootKind.Downloads => "\uE896",
        RootKind.SavedGames or RootKind.SteamGame or RootKind.SteamData => "\uE7FC",
        RootKind.Disk => "\uEDA2",
        RootKind.Bookmarks => "\uE734",
        RootKind.Wallpaper => "\uE771",
        RootKind.Software => "\uE71D",
        _ => Folder,
    };

    public static string Of(LinkKind kind) => kind switch
    {
        LinkKind.Ethernet => Cable,
        LinkKind.WiFi => WiFi,
        _ => Computer,
    };
}
