using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using QARecorder.Core;

namespace QARecorder.App;

/// <summary>What the buttons of the main window do; the application supplies it.</summary>
internal sealed record WindowActions(Action ChooseFolder, Action SelectRegion, Action ToggleRecording, Action MarkBug, Action OpenFolder);

/// <summary>
/// The main window: session settings, quality, retention and the start/stop button. Closing it
/// hides it; the program keeps running in the notification area.
///
/// The window holds no logic. Whenever the view model changes, <see cref="Refresh"/> copies
/// everything from it into the controls; whatever the user changes goes straight to the view model.
/// </summary>
internal sealed class MainWindow : Window
{
    private static readonly Brush Hairline = Frozen(0x33, 0x80, 0x80, 0x80);
    private static readonly Brush Card = Frozen(0x0D, 0x80, 0x80, 0x80);
    private static readonly Brush Problem = Frozen(0xFF, 0xD1, 0x34, 0x38);
    private static readonly Brush Grey = Frozen(0xFF, 0x8A, 0x8A, 0x8A);
    private static readonly Brush Red = Frozen(0xFF, 0xE5, 0x34, 0x3A);
    private static readonly Brush Orange = Frozen(0xFF, 0xF5, 0x9E, 0x0B);
    private static readonly Brush StartBlue = Frozen(0xFF, 0x00, 0x67, 0xC0);
    private static readonly Brush StopRed = Frozen(0xFF, 0xD1, 0x34, 0x38);

    private readonly MainViewModel model;
    private readonly WindowActions actions;
    private bool refreshing;
    private bool closingForGood;
    private bool excludedFromCapture;

    private readonly StackPanel settingsPanel = new() { Margin = new Thickness(16, 16, 16, 0) };
    private readonly TextBox titleBox = new() { MinWidth = 300, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock titlePlaceholder = new()
    {
        Text = "Например: Регресс 2.14 — корзина", Opacity = 0.45, IsHitTestVisible = false,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0),
    };
    private readonly TextBlock folderText = Trimmed(300);
    private readonly TextBlock regionText = Trimmed(290);
    private readonly Button fullScreenButton = new() { Content = "Весь экран" };
    private readonly NumberBox segmentBox = new(RecorderSettings.MinSegmentMinutes, RecorderSettings.MaxSegmentMinutes);
    private readonly ComboBox fpsBox = new() { MinWidth = 90 };
    private readonly ComboBox scaleBox = new() { MinWidth = 250 };
    private readonly ComboBox qualityBox = new() { MinWidth = 160 };
    private readonly CheckBox cursorBox = new() { Content = "Показывать курсор мыши" };
    private readonly TextBlock encoderHint = Secondary();
    private readonly CheckBox autoDeleteBox = new() { Content = "Удалять старые записи автоматически" };
    private readonly NumberBox retentionBox = new(RecorderSettings.MinRetentionDays, RecorderSettings.MaxRetentionDays);

    private readonly Ellipse statusDot = new() { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock statusText = new() { FontWeight = FontWeights.SemiBold, FontSize = 15 };
    private readonly TextBlock detailsText = Secondary();
    private readonly Button openFolderButton = new() { Content = "Открыть папку", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock messageText = new() { Foreground = Problem, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Button bugButton = new() { Content = MainViewModel.MarkBugText, ToolTip = MainViewModel.MarkBugHelp, Height = 38, Margin = new Thickness(0, 0, 10, 0) };
    private readonly Button toggleButton = new()
    {
        Height = 38, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Template = SolidButtonTemplate(),
    };
    private readonly Grid buttons = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly TextBlock footerHint = Secondary();

    /// <param name="classicLook">Skip the Windows 11 look: the escape hatch if it misbehaves on some computer.</param>
    public MainWindow(MainViewModel model, WindowActions actions, bool classicLook)
    {
        this.model = model;
        this.actions = actions;
        Title = "QA Recorder";
        Width = 620;
        Height = Math.Min(820, Math.Max(520, SystemParameters.WorkArea.Height - 40));
        MinWidth = 600;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;

        if (!classicLook)
        {
            try
            {
                ThemeMode = ThemeMode.System;
                UsesModernLook = true;
            }
            catch (Exception error)
            {
                AppLog.Error("The Windows 11 look is not available", error);
            }
        }
        Content = Build();
        Wire();
        model.PropertyChanged += (_, _) => Refresh();
        Refresh();
        SourceInitialized += (_, _) =>
        {
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(Hook);
            UpdateCaptureExclusion();
        };
    }

    /// <summary>Whether the Windows 11 look was applied; for the interface check.</summary>
    public bool UsesModernLook { get; }

    /// <summary>Windows told us the monitors changed (plugged, unplugged, resolution).</summary>
    public event Action? DisplaysChanged;

    /// <summary>The window was closed by the user and went into hiding.</summary>
    public event Action? HiddenByUser;

    public void ShowAndActivate()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        // Called from a hot key, Windows may refuse to bring a window forward; this nudge gets it on top anyway.
        Topmost = true;
        Topmost = false;
        model.RefreshDisplays();
    }

    /// <summary>Closes the window for real, when the application quits.</summary>
    public void CloseForGood()
    {
        closingForGood = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (closingForGood) return;
        e.Cancel = true;
        Hide();
        HiddenByUser?.Invoke();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        // A cheap way to notice a folder deleted or a monitor changed while we were in the background.
        model.RefreshDisplays();
    }

    // Layout ------------------------------------------------------------------------------------

    private UIElement Build()
    {
        foreach (var rate in MainViewModel.FrameRates) fpsBox.Items.Add(rate.ToString(CultureInfo.InvariantCulture));
        scaleBox.Items.Add("Обычная — легче");
        scaleBox.Items.Add("Как на экране — чётче, тяжелее");
        qualityBox.Items.Add("Экономное");
        qualityBox.Items.Add("Стандартное");
        qualityBox.Items.Add("Высокое");

        var title = new Grid { Children = { titleBox, titlePlaceholder } };
        var titleRow = Row("Заголовок", title);
        title.HorizontalAlignment = HorizontalAlignment.Stretch;

        settingsPanel.Children.Add(Section(
            "Сессия",
            "Заголовок попадает в имя папки сессии и каждого файла. На каждую запись создаётся отдельная папка.",
            titleRow,
            Row("Папка для записей", Together(folderText, MakeButton("Выбрать…", actions.ChooseFolder))),
            Row("Область записи", Together(regionText, MakeButton("Выбрать…", actions.SelectRegion), fullScreenButton))));

        encoderHint.Margin = new Thickness(12, 8, 12, 10);
        settingsPanel.Children.Add(Section(
            "Запись",
            null,
            Row("Длина одного файла", segmentBox),
            Row("Кадров в секунду", fpsBox),
            Row("Чёткость", scaleBox),
            Row("Качество", qualityBox),
            Whole(cursorBox),
            encoderHint));

        settingsPanel.Children.Add(Section(
            "Хранение",
            "Папка сессии удаляется целиком, когда с её последнего файла прошло указанное число дней. "
            + "Удаляются только папки, созданные QA Recorder.",
            Whole(autoDeleteBox),
            Row("Хранить записи", retentionBox)));

        var status = new Grid();
        status.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        status.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        status.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var statusLines = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { statusText, detailsText } };
        Grid.SetColumn(statusLines, 1);
        Grid.SetColumn(openFolderButton, 2);
        status.Children.Add(statusDot);
        status.Children.Add(statusLines);
        status.Children.Add(openFolderButton);

        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bugButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        toggleButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        buttons.Children.Add(bugButton);
        buttons.Children.Add(toggleButton);

        footerHint.Margin = new Thickness(0, 10, 0, 0);
        var footer = new Border
        {
            BorderBrush = Hairline, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(16),
            Child = new StackPanel { Children = { status, messageText, buttons, footerHint } },
        };
        DockPanel.SetDock(footer, Dock.Bottom);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = settingsPanel,
        };
        return new DockPanel { Children = { footer, scroll } };
    }

    private void Wire()
    {
        titleBox.TextChanged += (_, _) => FromUser(() => model.Title = titleBox.Text);
        fullScreenButton.Click += (_, _) => model.UseFullScreen();
        segmentBox.ValueEntered += value => model.SegmentMinutes = value;
        retentionBox.ValueEntered += value => model.RetentionDays = value;
        fpsBox.SelectionChanged += (_, _) => FromUser(() =>
        {
            if (fpsBox.SelectedIndex >= 0) model.Fps = MainViewModel.FrameRates[fpsBox.SelectedIndex];
        });
        scaleBox.SelectionChanged += (_, _) => FromUser(() => model.Scale = scaleBox.SelectedIndex == 1 ? CaptureScale.Native : CaptureScale.Standard);
        qualityBox.SelectionChanged += (_, _) => FromUser(() => model.Quality = qualityBox.SelectedIndex switch
        {
            0 => QualityPreset.Economy,
            2 => QualityPreset.High,
            _ => QualityPreset.Standard,
        });
        cursorBox.Click += (_, _) => model.ShowsCursor = cursorBox.IsChecked == true;
        autoDeleteBox.Click += (_, _) => model.AutoDeleteEnabled = autoDeleteBox.IsChecked == true;
        openFolderButton.Click += (_, _) => actions.OpenFolder();
        bugButton.Click += (_, _) => actions.MarkBug();
        toggleButton.Click += (_, _) => actions.ToggleRecording();
    }

    /// <summary>A control changed. Changes made by <see cref="Refresh"/> itself are not the user's.</summary>
    private void FromUser(Action change)
    {
        if (!refreshing) change();
    }

    // View model → controls -----------------------------------------------------------------------

    private void Refresh()
    {
        refreshing = true;
        try
        {
            settingsPanel.IsEnabled = model.CanEditSettings;

            if (titleBox.Text != model.Title) titleBox.Text = model.Title;
            titlePlaceholder.Visibility = Shown(model.Title.Length == 0);
            folderText.Text = model.FolderText;
            folderText.ToolTip = model.OutputFolderPath;
            Mark(folderText, model.IsFolderMissing);
            regionText.Text = model.RegionText;
            regionText.ToolTip = model.RegionText;
            Mark(regionText, model.IsRegionProblem);
            fullScreenButton.Visibility = Shown(model.CanUseFullScreen);
            // The «Весь экран» button takes its room from the text.
            regionText.MaxWidth = model.CanUseFullScreen ? 190 : 290;

            segmentBox.Show(model.SegmentMinutes, model.SegmentUnit);
            fpsBox.SelectedIndex = IndexOf(MainViewModel.FrameRates, model.Fps);
            scaleBox.SelectedIndex = model.Scale == CaptureScale.Native ? 1 : 0;
            qualityBox.SelectedIndex = model.Quality switch
            {
                QualityPreset.Economy => 0,
                QualityPreset.High => 2,
                _ => 1,
            };
            cursorBox.IsChecked = model.ShowsCursor;
            encoderHint.Text = model.EncoderHint ?? "";
            encoderHint.Visibility = Shown(model.EncoderHint is not null);

            autoDeleteBox.IsChecked = model.AutoDeleteEnabled;
            retentionBox.Show(model.RetentionDays, model.RetentionUnit);
            retentionBox.IsEnabled = model.AutoDeleteEnabled;

            statusDot.Fill = model.Status switch
            {
                StatusKind.Recording => Red,
                StatusKind.Paused => Orange,
                _ => Grey,
            };
            statusText.Text = model.StatusText;
            detailsText.Text = model.DetailsText ?? "";
            detailsText.Visibility = Shown(model.DetailsText is not null);
            openFolderButton.Visibility = Shown(model.FolderToOpen is not null);
            messageText.Text = model.Message ?? "";
            messageText.Visibility = Shown(model.Message is not null);

            bugButton.Visibility = Shown(model.IsActive);
            bugButton.IsEnabled = model.CanMarkBug;
            Grid.SetColumn(toggleButton, model.IsActive ? 1 : 0);
            Grid.SetColumnSpan(toggleButton, model.IsActive ? 1 : 2);
            toggleButton.Content = (model.IsActive ? "■  " : "●  ") + model.ToggleText;
            toggleButton.IsEnabled = model.CanToggle;
            // Blue «Начать запись», red «Остановить запись», like in the macOS app.
            toggleButton.Background = model.IsActive ? StopRed : StartBlue;
            footerHint.Text = model.FooterHint;
        }
        finally
        {
            refreshing = false;
        }
        UpdateCaptureExclusion();
    }

    /// <summary>
    /// While a recording is on, this window is kept out of it (as the macOS app does). Not at
    /// other times: Windows hides such a window from every screenshot and screen share as well.
    /// </summary>
    private void UpdateCaptureExclusion()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0 || excludedFromCapture == model.IsActive) return;
        if (Win32.SetExcludedFromCapture(handle, model.IsActive)) excludedFromCapture = model.IsActive;
    }

    private nint Hook(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == Win32.WmDisplayChange) Dispatcher.BeginInvoke(() => DisplaysChanged?.Invoke());
        return 0;
    }

    // Building blocks -----------------------------------------------------------------------------

    /// <summary>A header, a rounded card with rows separated by hairlines, and an optional note under it.</summary>
    private static UIElement Section(string header, string? note, params UIElement[] rows)
    {
        var card = new StackPanel();
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 0) card.Children.Add(new Border { Height = 1, Background = Hairline, Margin = new Thickness(12, 0, 12, 0) });
            card.Children.Add(rows[i]);
        }
        var section = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
        section.Children.Add(new TextBlock { Text = header, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 0, 0, 6) });
        section.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Hairline, Background = Card, Child = card,
        });
        if (note is not null)
        {
            var text = Secondary();
            text.Text = note;
            text.Margin = new Thickness(4, 6, 4, 0);
            section.Children.Add(text);
        }
        return section;
    }

    /// <summary>A label on the left, a control on the right.</summary>
    private static Grid Row(string label, FrameworkElement control)
    {
        var row = new Grid { Margin = new Thickness(12, 8, 12, 8), MinHeight = 32 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) });
        control.HorizontalAlignment = HorizontalAlignment.Right;
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        return row;
    }

    /// <summary>A row taken by one control, e.g. a check box with its own text.</summary>
    private static UIElement Whole(FrameworkElement control)
    {
        control.VerticalAlignment = VerticalAlignment.Center;
        return new Border { Padding = new Thickness(12, 8, 12, 8), MinHeight = 48, Child = control };
    }

    private static StackPanel Together(params FrameworkElement[] parts)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var part in parts)
        {
            part.VerticalAlignment = VerticalAlignment.Center;
            if (panel.Children.Count > 0) part.Margin = new Thickness(8, 0, 0, 0);
            panel.Children.Add(part);
        }
        return panel;
    }

    /// <summary>
    /// The look of the main button: a rounded rectangle of the button's own colour. Its own
    /// template, so that the colour holds under the mouse pointer whatever theme Windows runs.
    /// </summary>
    private static ControlTemplate SolidButtonTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        template.Triggers.Add(new Trigger { Property = IsMouseOverProperty, Value = true, Setters = { new Setter(OpacityProperty, 0.9) } });
        template.Triggers.Add(new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true, Setters = { new Setter(OpacityProperty, 0.75) } });
        template.Triggers.Add(new Trigger { Property = IsEnabledProperty, Value = false, Setters = { new Setter(OpacityProperty, 0.4) } });
        return template;
    }

    private static Button MakeButton(string text, Action click)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => click();
        return button;
    }

    private static TextBlock Secondary() => new() { Opacity = 0.65, TextWrapping = TextWrapping.Wrap };

    private static TextBlock Trimmed(double maxWidth) => new() { MaxWidth = maxWidth, TextTrimming = TextTrimming.CharacterEllipsis };

    private static void Mark(TextBlock text, bool problem)
    {
        if (problem) text.Foreground = Problem;
        else text.ClearValue(TextBlock.ForegroundProperty);
    }

    private static Visibility Shown(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private static int IndexOf(IReadOnlyList<int> values, int value)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] == value) return i;
        }
        return -1;
    }

    private static Brush Frozen(byte alpha, byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }
}

/// <summary>A whole number with − and + buttons and its unit: «− [ 3 ] + минуты».</summary>
internal sealed class NumberBox : StackPanel
{
    private readonly int minimum;
    private readonly int maximum;
    private readonly TextBox box = new() { Width = 64, TextAlignment = TextAlignment.Right, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock unit = new() { Width = 56, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private int shown;

    public NumberBox(int minimum, int maximum)
    {
        this.minimum = minimum;
        this.maximum = maximum;
        Orientation = Orientation.Horizontal;
        var less = new Button { Content = "−", Width = 34, Margin = new Thickness(0, 0, 6, 0), ToolTip = "Меньше" };
        var more = new Button { Content = "+", Width = 34, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Больше" };
        less.Click += (_, _) => Enter(Typed() - 1);
        more.Click += (_, _) => Enter(Typed() + 1);
        Children.Add(less);
        Children.Add(box);
        Children.Add(more);
        Children.Add(unit);

        box.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsAsciiDigit);
        box.LostKeyboardFocus += (_, _) => Enter(Typed());
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Enter(Typed());
            box.SelectAll();
        };
    }

    /// <summary>The user entered a number, already within the limits.</summary>
    public event Action<int>? ValueEntered;

    /// <summary>Displays the current value. Text being typed right now is left alone.</summary>
    public void Show(int value, string unitText)
    {
        shown = value;
        unit.Text = unitText;
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (!box.IsKeyboardFocused && box.Text != text) box.Text = text;
    }

    /// <summary>What is in the field; if that is not a number, the value shown last.</summary>
    private int Typed() => int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : shown;

    private void Enter(int value)
    {
        value = Math.Clamp(value, minimum, maximum);
        box.Text = value.ToString(CultureInfo.InvariantCulture);
        if (value != shown) ValueEntered?.Invoke(value);
    }
}
