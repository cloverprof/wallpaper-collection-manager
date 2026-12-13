using WallArchivist.Services;
using Microsoft.UI.Xaml.Automation;
using WallArchivist.Classification;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private bool _applyingSavedGalleryView;

    private void GalleryViewsButton_Click(object sender, RoutedEventArgs e)
    {
        var list = new StackPanel { Spacing = 4 };
        var scroll = new ScrollViewer { Content = list, MaxHeight = 240 };
        var save = new Button { Content = UiText.Get("保存当前视图"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var panel = new StackPanel { MinWidth = 216, MaxWidth = 296, Spacing = 8 };
        var flyout = new Flyout { Content = panel };
        foreach (var saved in ViewModel.SavedGalleryViews)
        {
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var apply = new Button
            {
                Content = new TextBlock { Text = saved.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left
            };
            ToolTipService.SetToolTip(apply, saved.Name);
            apply.Click += async (_, _) =>
            {
                flyout.Hide();
                await ApplySavedGalleryViewAsync(saved);
            };
            var remove = new Button { Width = 32, Padding = new Thickness(0), Content = new SymbolIcon(Symbol.Delete) };
            string removeLabel = UiText.Format($"删除视图「{saved.Name}」");
            AutomationProperties.SetName(remove, removeLabel);
            ToolTipService.SetToolTip(remove, removeLabel);
            remove.Click += (_, _) =>
            {
                try
                {
                    ViewModel.RemoveGalleryView(saved.Name);
                    list.Children.Remove(row);
                    if (list.Children.Count == 0) panel.Children.Remove(scroll);
                }
                catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("删除视图失败"), error.Message); }
            };
            row.Children.Add(apply);
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            list.Children.Add(row);
        }
        save.Click += async (_, _) =>
        {
            flyout.Hide();
            await SaveCurrentGalleryViewAsync();
        };
        if (list.Children.Count > 0) panel.Children.Add(scroll);
        panel.Children.Add(save);
        flyout.ShowAt(GalleryViewsButton);
    }

    private async Task SaveCurrentGalleryViewAsync()
    {
        if (ViewModel.IsLoading || _isBatchMode || ViewModel.GeneralSceneryOnly) return;
        var input = new InputDialog
        {
            TitleText = UiText.Get("保存当前视图"), RequireNonEmpty = true,
            Validator = name => name.Length > 60 ? UiText.Get("名称最多 60 个字符。")
                : ViewModel.SavedGalleryViews.Any(view => string.Equals(view.Name, name, StringComparison.OrdinalIgnoreCase))
                    ? UiText.Get("已有这个名称的视图。") : null
        };
        if (!await input.ShowCenteredAsync()) return;

        var view = new SavedGalleryView(input.Input.Trim(),
            _folderPath.Folders.Select(folder => new SavedGalleryFolder(folder.Key, folder.Name)).ToArray(),
            new Dictionary<int, FacetKind>(_folderPath.Groupings), (int)ViewModel.R18Mode, ViewModel.MissingCharacterOnly,
            SearchBox.Text, ClassificationFolderSearch.Text, ClassificationPanel.Visibility == Visibility.Visible,
            _showFolderWallpapers, ViewModel.GallerySortRules.ToArray(), ViewModel.AgeRatings);
        try
        {
            ViewModel.SaveGalleryView(view);
            ShowToastNotification(UiText.Get("已保存视图"), view.Name);
        }
        catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("保存视图失败"), error.Message); }
    }

    private async Task ApplySavedGalleryViewAsync(SavedGalleryView view)
    {
        if (ViewModel.IsLoading || _isBatchMode || ViewModel.GeneralSceneryOnly || _applyingSavedGalleryView) return;
        _applyingSavedGalleryView = true;
        try
        {
            if (_showingPendingReviews) SetPendingReviewsVisible(false);
            if (WallpaperSetsToggle.IsChecked == true) SetWallpaperSetsOpen(false);
            ViewModel.SaveGallerySortRules(view.SortRules);
            _folderPath.RestoreGroupings(view.Groupings);
            _folderPath.RestoreFolders(view.ClassificationOpen ? view.Folders : []);
            ViewModel.SetClassificationFilters(_folderPath.Filters);

            ViewModel.AgeRatings = view.GetAgeRatings();
            RefreshAgeRatingFilters();
            MissingCharacterToggle.IsChecked = view.MissingCharacterOnly;
            ViewModel.MissingCharacterOnly = view.MissingCharacterOnly;
            SearchBox.Text = view.SearchText;
            ViewModel.SearchText = view.SearchText;
            ClassificationToggle.IsChecked = view.ClassificationOpen;
            ClassificationPanel.Visibility = view.ClassificationOpen ? Visibility.Visible : Visibility.Collapsed;
            _showFolderWallpapers = view.ShowWallpapers;
            UpdateClassificationNavigation();
            ClassificationFolderSearch.Text = view.FolderSearch;
            UpdateToolbarLayout();
            UpdateUI(resetScroll: true);
        }
        catch (Exception error) when (IsBatchError(error)) { ShowToastNotification(UiText.Get("打开视图失败"), error.Message); }
        finally { _applyingSavedGalleryView = false; }
        await RefreshSortSubscriptionTimesAsync();
    }
}
