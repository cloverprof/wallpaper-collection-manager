using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using WallArchivist.Services;

namespace WallArchivist.Views;

/// <summary>
/// Shared, calm native-WinUI control panel for customizing gallery card geometry,
/// metadata placement, density, title lines, preview fitting, and badges.
/// Reused by both the gallery toolbar quick flyout and the Appearance dialog.
/// </summary>
internal sealed class CardCustomizationPanel
{
    private readonly Func<AppearanceSettings> _readCurrent;
    private readonly Action<AppearanceSettings> _applyChange;
    private readonly bool _compact;
    private readonly ToggleButton[] _aspectButtons = new ToggleButton[3];
    private readonly ToggleButton[] _layoutButtons = new ToggleButton[4];
    private readonly ToggleButton[] _densityButtons = new ToggleButton[3];
    private readonly ToggleButton[] _lineButtons = new ToggleButton[2];
    private readonly ToggleSwitch _fillSwitch = new() { OffContent = "", OnContent = "", MinWidth = 0, Width = 46 };
    private readonly CheckBox _typeBadgeCheck = new() { MinWidth = 0 };
    private readonly CheckBox _sizeBadgeCheck = new() { MinWidth = 0 };
    private readonly CheckBox _ratingBadgeCheck = new() { MinWidth = 0 };
    private bool _syncing;

    internal StackPanel Root { get; }

    internal CardCustomizationPanel(
        Func<AppearanceSettings> readCurrent,
        Action<AppearanceSettings> applyChange,
        bool compact)
    {
        _readCurrent = readCurrent;
        _applyChange = applyChange;
        _compact = compact;
        Root = new StackPanel { Spacing = compact ? 9 : 10 };
        Build();
        Sync(readCurrent());
    }

    private void Build()
    {
        if (!_compact)
        {
            Root.Children.Add(new TextBlock
            {
                Text = UiText.Get("壁纸卡片"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold
            });
        }

        // Aspect ratio
        var aspectValues = new[] { CardAspectRatio.Square, CardAspectRatio.FourThree, CardAspectRatio.Widescreen };
        var aspectLabels = _compact
            ? new[] { "1:1", "4:3", "16:9" }
            : new[] { UiText.Get("1:1 完整"), UiText.Get("4:3 均衡"), UiText.Get("16:9 横卡") };
        Root.Children.Add(BuildSegmentedSection(
            UiText.Get("封面画幅"),
            _aspectButtons,
            aspectLabels,
            index => Commit(current => current with { CardAspectRatio = aspectValues[index] })));

        // Info layout: Caption ("题注") default, Frosted Overlay ("磨砂叠加"), Clean Overlay ("极净叠加"), Minimal ("纯图").
        var layoutValues = new[] { CardInfoLayout.Footer, CardInfoLayout.Overlay, CardInfoLayout.CleanOverlay, CardInfoLayout.Minimal };
        var layoutLabels = _compact
            ? new[] { UiText.Get("题注"), UiText.Get("磨砂"), UiText.Get("极净"), UiText.Get("纯图") }
            : new[] { UiText.Get("题注"), UiText.Get("磨砂叠加"), UiText.Get("极净叠加"), UiText.Get("纯图") };
        Root.Children.Add(BuildSegmentedSection(
            UiText.Get("信息排布"),
            _layoutButtons,
            layoutLabels,
            index => Commit(current => current with { CardInfoLayout = layoutValues[index], CardLayoutUserSet = true })));

        // Density
        var densityValues = new[] { CardDensity.Compact, CardDensity.Standard, CardDensity.Large };
        var densityLabels = new[] { UiText.Get("紧凑"), UiText.Get("标准"), UiText.Get("大图") };
        Root.Children.Add(BuildSegmentedSection(
            UiText.Get("卡片尺寸"),
            _densityButtons,
            densityLabels,
            index => Commit(current => current with { CardDensity = densityValues[index] })));

        // Title lines
        var lineLabels = new[] { UiText.Get("1 行"), UiText.Get("2 行") };
        Root.Children.Add(BuildSegmentedSection(
            UiText.Get("标题行数"),
            _lineButtons,
            lineLabels,
            index => Commit(current => current with { CardTitleLines = index == 0 ? 1 : 2 })));

        // FillPreviews switch
        string fillLabel = UiText.Get("缩略图铺满画框");
        AutomationProperties.SetName(_fillSwitch, fillLabel);
        _fillSwitch.Toggled += (_, _) =>
        {
            if (_syncing) return;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            Commit(current => current with { FillPreviews = _fillSwitch.IsOn });
        };
        var fillRow = new Grid { ColumnSpacing = 8 };
        fillRow.ColumnDefinitions.Add(new ColumnDefinition());
        fillRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var fillText = new TextBlock
        {
            Text = fillLabel,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetColumn(_fillSwitch, 1);
        fillRow.Children.Add(fillText);
        fillRow.Children.Add(_fillSwitch);
        Root.Children.Add(fillRow);

        if (!_compact)
        {
            Root.Children.Add(new TextBlock
            {
                Text = UiText.Get("1:1 封面在 1:1 画框内默认零裁切；关闭铺满后，罕见横图与竖图也会完整显示。"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeService.Brush("TextSecondaryBrush")
            });
        }

        // Badges
        var badgeSection = new StackPanel { Spacing = 5 };
        badgeSection.Children.Add(SectionLabel(UiText.Get("显示角标")));
        var badgeGrid = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < 3; i++) badgeGrid.ColumnDefinitions.Add(new ColumnDefinition());

        SetupBadgeCheck(_typeBadgeCheck, UiText.Get("类型"), isChecked => current => current with { CardShowTypeBadge = isChecked });
        SetupBadgeCheck(_sizeBadgeCheck, UiText.Get("大小"), isChecked => current => current with { CardShowSizeBadge = isChecked });
        SetupBadgeCheck(_ratingBadgeCheck, UiText.Get("分级"), isChecked => current => current with { CardShowRatingBadge = isChecked });

        Grid.SetColumn(_typeBadgeCheck, 0);
        Grid.SetColumn(_sizeBadgeCheck, 1);
        Grid.SetColumn(_ratingBadgeCheck, 2);
        badgeGrid.Children.Add(_typeBadgeCheck);
        badgeGrid.Children.Add(_sizeBadgeCheck);
        badgeGrid.Children.Add(_ratingBadgeCheck);
        badgeSection.Children.Add(badgeGrid);
        Root.Children.Add(badgeSection);
    }

    private void SetupBadgeCheck(CheckBox box, string label, Func<bool, Func<AppearanceSettings, AppearanceSettings>> updater)
    {
        box.Content = new TextBlock { Text = label, FontSize = 12.5 };
        AutomationProperties.SetName(box, label);
        box.Click += (_, _) =>
        {
            if (_syncing) return;
            UiSoundService.Shared.Play(UiSoundCue.Tap);
            Commit(updater(box.IsChecked == true));
        };
    }

    private static TextBlock SectionLabel(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = ThemeService.Brush("TextSecondaryBrush")
    };

    private StackPanel BuildSegmentedSection(
        string title,
        ToggleButton[] buttons,
        string[] labels,
        Action<int> onSelected)
    {
        var section = new StackPanel { Spacing = 4 };
        section.Children.Add(SectionLabel(title));
        var row = new Grid { ColumnSpacing = 5 };
        for (int i = 0; i < buttons.Length; i++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition());
            int index = i;
            var btn = new ToggleButton
            {
                Content = labels[i],
                FontSize = 12,
                MinWidth = 0,
                MinHeight = 30,
                Padding = new Thickness(4, 3, 4, 3),
                CornerRadius = new CornerRadius(6),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            AutomationProperties.SetName(btn, $"{title} · {labels[i]}");
            btn.Click += (_, _) =>
            {
                if (_syncing) return;
                UiSoundService.Shared.Play(UiSoundCue.Tap);
                onSelected(index);
            };
            Grid.SetColumn(btn, i);
            row.Children.Add(btn);
            buttons[i] = btn;
        }
        section.Children.Add(row);
        return section;
    }

    private void Commit(Func<AppearanceSettings, AppearanceSettings> mutate)
    {
        var next = mutate(_readCurrent()).Normalize();
        _applyChange(next);
        Sync(next);
    }

    internal void Sync(AppearanceSettings prefs)
    {
        _syncing = true;
        try
        {
            SetActive(_aspectButtons, prefs.CardAspectRatio switch
            {
                CardAspectRatio.FourThree => 1,
                CardAspectRatio.Widescreen => 2,
                _ => 0
            });
            SetActive(_layoutButtons, prefs.CardInfoLayout switch
            {
                CardInfoLayout.Overlay => 1,
                CardInfoLayout.CleanOverlay => 2,
                CardInfoLayout.Minimal => 3,
                _ => 0
            });
            SetActive(_densityButtons, prefs.CardDensity switch
            {
                CardDensity.Compact => 0,
                CardDensity.Large => 2,
                _ => 1
            });
            SetActive(_lineButtons, CardLayoutSpec.ResolveTitleMaxLines(prefs.CardTitleLines) == 1 ? 0 : 1);
            _fillSwitch.IsOn = prefs.FillPreviews;
            _typeBadgeCheck.IsChecked = prefs.CardShowTypeBadge;
            _sizeBadgeCheck.IsChecked = prefs.CardShowSizeBadge;
            _ratingBadgeCheck.IsChecked = prefs.CardShowRatingBadge;
        }
        finally
        {
            _syncing = false;
        }
    }

    private static void SetActive(ToggleButton[] buttons, int activeIndex)
    {
        for (int i = 0; i < buttons.Length; i++)
        {
            if (buttons[i] is not null)
                buttons[i].IsChecked = i == activeIndex;
        }
    }
}

public sealed partial class MainPage
{
    private CardCustomizationPanel? _cardViewQuickPanel;

    private void ConfigureCardViewFlyout()
    {
        TrackHeaderAnchoredFlyout(CardViewFlyout);
        CardViewFlyout.Opening += CardViewFlyout_Opening;
    }

    private void CardViewFlyout_Opening(object? sender, object e)
    {
        if (_cardViewQuickPanel is null)
        {
            _cardViewQuickPanel = new CardCustomizationPanel(
                readCurrent: () => ThemeService.Active.Current,
                applyChange: ApplyQuickCardSettings,
                compact: true);
            CardViewFlyoutHost.Children.Add(_cardViewQuickPanel.Root);
        }
        else
        {
            _cardViewQuickPanel.Sync(ThemeService.Active.Current);
        }
    }

    private void ApplyQuickCardSettings(AppearanceSettings next)
    {
        var themes = ThemeService.Active;
        var current = themes.Current;
        if (CardStyleSignature.From(current) == CardStyleSignature.From(next)
            && current.CardLayoutUserSet == next.CardLayoutUserSet)
            return;

        // Apply live first, then persist only the card fields onto disk so unsaved edits never leak.
        themes.Apply(next);
        try
        {
            string directory = LocalDataPaths.ProfileDirectory;
            var disk = AppearanceSettings.Read(directory);
            var persisted = (disk with
            {
                CardAspectRatio = next.CardAspectRatio,
                CardInfoLayout = next.CardInfoLayout,
                CardLayoutUserSet = next.CardLayoutUserSet,
                CardDensity = next.CardDensity,
                CardTitleLines = next.CardTitleLines,
                FillPreviews = next.FillPreviews,
                CardShowTypeBadge = next.CardShowTypeBadge,
                CardShowSizeBadge = next.CardShowSizeBadge,
                CardShowRatingBadge = next.CardShowRatingBadge
            }).Normalize();
            persisted.Save(directory);
            themes.RecordPersisted(persisted);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Could not persist quick card settings: {ex.Message}");
        }
    }
}
