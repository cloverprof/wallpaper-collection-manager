using WallArchivist.Services;

namespace WallArchivist.Views;

public sealed partial class MainPage
{
    private sealed partial class AppearanceEditor
    {
        private CardCustomizationPanel? _cardPanel;

        private void BuildCardCustomization()
        {
            _cardPanel = new CardCustomizationPanel(
                readCurrent: () => Current,
                applyChange: Preview,
                compact: false);
            _performance.Children.Add(_cardPanel.Root);
        }

        private void SyncCardCustomization() => _cardPanel?.Sync(Current);
    }
}
