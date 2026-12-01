using Avalonia.Controls;
using WebAutomater.Gui.ViewModels;

namespace WebAutomater.Gui.Views;

/// <summary>Önceden analiz edilmiş gruplar varken sıfırdan mı yoksa yalnızca eksikler mi analiz edilsin diye sorar.</summary>
public partial class AnalyzeModeWindow : Window
{
    public AnalyzeModeWindow() : this(0)
    {
    }

    public AnalyzeModeWindow(int previousCount)
    {
        InitializeComponent();
        MessageText.Text = $"Bu klasörde önceden analiz edilmiş {previousCount} grup var. Sıfırdan analiz edilsin mi?";
        ScratchButton.Click += (_, _) => Close(AnalyzeMode.FromScratch);
        MissingButton.Click += (_, _) => Close(AnalyzeMode.OnlyMissing);
        CancelButton.Click += (_, _) => Close(null);
    }
}
