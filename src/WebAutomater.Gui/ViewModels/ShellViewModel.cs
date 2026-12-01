using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace WebAutomater.Gui.ViewModels;

/// <summary>Ana pencere: web otomasyon görünüm modeli ve hata bildirimleri.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    public ShellViewModel()
    {
        Automation.PropertyChanged += OnAutomationPropertyChanged;
        AppErrors.Raised += ShowNotice;
    }

    // ---------- Hata bildirimleri ----------

    private const int MaxNotices = 3;
    private static readonly TimeSpan NoticeLifetime = TimeSpan.FromSeconds(12);

    /// <summary>Sağ alt köşedeki kısa hata bildirimleri; birkaç saniye sonra kendiliğinden kapanır.</summary>
    public ObservableCollection<ErrorNotice> Notices { get; } = [];

    public bool HasNotices => Notices.Count > 0;

    private void ShowNotice(ErrorNotice notice)
    {
        // Aynı hata art arda yağıyorsa ekranı doldurmasın.
        if (Notices.Any(n => n.Message == notice.Message))
            return;
        Notices.Add(notice);
        while (Notices.Count > MaxNotices)
            Notices.RemoveAt(0);
        OnPropertyChanged(nameof(HasNotices));
        DispatcherTimer.RunOnce(() => DismissNotice(notice), NoticeLifetime);
    }

    [RelayCommand]
    private void DismissNotice(ErrorNotice? notice)
    {
        if (notice is not null && Notices.Remove(notice))
            OnPropertyChanged(nameof(HasNotices));
    }

    [RelayCommand]
    private void OpenLogFolder() => AppErrors.OpenLogFolder();

    public MainWindowViewModel Automation { get; } = new();

    public string WindowTitle => Automation.WindowTitle;

    private void OnAutomationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WindowTitle))
            OnPropertyChanged(nameof(WindowTitle));
    }

    public void Shutdown()
    {
        Automation.Shutdown();
    }
}
