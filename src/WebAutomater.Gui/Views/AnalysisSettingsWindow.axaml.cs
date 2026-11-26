using Avalonia.Controls;

namespace WebAutomater.Gui.Views;

/// <summary>Otomatik analizin API ayarları; değişiklikler kendiliğinden kaydedilir.</summary>
public partial class AnalysisSettingsWindow : Window
{
    public AnalysisSettingsWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
    }
}
