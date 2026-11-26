using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WebAutomater.Core.Analysis;

namespace WebAutomater.Gui.ViewModels;

/// <summary>Analiz API'sinin ayar penceresi: adres, yöntem, başlıklar, gövde şablonu, sonuç alanı.</summary>
public sealed partial class AnalysisSettingsViewModel : ObservableObject
{
    private bool _loading;

    public AnalysisSettingsViewModel(AnalysisApiSettings settings)
    {
        Load(settings);
    }

    /// <summary>Bir ayar değişti: kaydedilmeli.</summary>
    public event Action? Changed;

    public IReadOnlyList<string> Methods => AnalysisRequestBuilder.Methods;

    [ObservableProperty] private string _endpoint = "";
    [ObservableProperty] private string _method = "POST";
    [ObservableProperty] private string _headers = "";
    [ObservableProperty] private string _body = "";
    [ObservableProperty] private string _resultField = "";
    [ObservableProperty] private string _mainDocumentKeywords = AnalysisApiSettings.DefaultKeywords;
    [ObservableProperty] private decimal? _timeoutSeconds = 300;
    [ObservableProperty] private decimal? _maxTextChars = 0;
    [ObservableProperty] private bool _allowInsecure;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrors))]
    private string _errors = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarnings))]
    private string _warnings = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestResult))]
    private string _testResult = "";

    [ObservableProperty] private bool _testResultIsError;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCommand))]
    private bool _isTesting;

    public bool HasErrors => Errors.Length > 0;

    public bool HasWarnings => Warnings.Length > 0;

    public bool HasTestResult => TestResult.Length > 0;

    public bool IsReady => !HasErrors;

    public AnalysisApiSettings ToSettings() => new()
    {
        Endpoint = Endpoint.Trim(),
        Method = string.IsNullOrWhiteSpace(Method) ? "POST" : Method.Trim().ToUpperInvariant(),
        Headers = Headers,
        Body = Body,
        ResultField = ResultField.Trim(),
        MainDocumentKeywords = MainDocumentKeywords,
        TimeoutSeconds = (int)Math.Clamp(TimeoutSeconds ?? 300, 10, 3600),
        MaxTextChars = (int)Math.Max(MaxTextChars ?? 0, 0),
        AllowInsecure = AllowInsecure,
    };

    private void Load(AnalysisApiSettings s)
    {
        _loading = true;
        Endpoint = s.Endpoint;
        Method = s.Method;
        Headers = s.Headers;
        Body = s.Body;
        ResultField = s.ResultField;
        MainDocumentKeywords = s.MainDocumentKeywords;
        TimeoutSeconds = s.TimeoutSeconds;
        MaxTextChars = s.MaxTextChars;
        AllowInsecure = s.AllowInsecure;
        _loading = false;
        Revalidate();
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_loading || e.PropertyName is nameof(Errors) or nameof(Warnings) or nameof(TestResult) or nameof(TestResultIsError)
                or nameof(IsTesting) or nameof(HasErrors) or nameof(HasWarnings) or nameof(HasTestResult) or nameof(IsReady))
            return;
        Revalidate();
        Changed?.Invoke();
    }

    private void Revalidate()
    {
        var (errors, warnings) = AnalysisRequestBuilder.Validate(ToSettings());
        Errors = string.Join(Environment.NewLine, errors.Select(e => "• " + e));
        Warnings = string.Join(Environment.NewLine, warnings.Select(w => "• " + w));
        OnPropertyChanged(nameof(IsReady));
    }

    /// <summary>Claude Messages API örneğini doldurur; ana doküman kelimeleri ve süre ayarları korunur.</summary>
    [RelayCommand]
    private void UseClaudeExample()
    {
        var example = AnalysisRequestBuilder.ClaudeExample(ToSettings());
        Load(example);
        Changed?.Invoke();
    }

    private bool CanTest() => !IsTesting;

    /// <summary>Örnek kısa bir metinle isteği gönderip sonucu gösterir.</summary>
    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        var settings = ToSettings();
        if (AnalysisRequestBuilder.Validate(settings).Errors is { Count: > 0 } errors)
        {
            ShowTest("Önce hataları düzeltin: " + errors[0], isError: true);
            return;
        }

        IsTesting = true;
        ShowTest("Gönderiliyor...", isError: false);
        try
        {
            using var client = AnalysisRunner.CreateClient(settings);
            var (status, statusText, body, error, elapsed) =
                await AnalysisRunner.SendAsync(client, settings, AnalysisRequestBuilder.Sample, CancellationToken.None);
            string? content = null;
            if (error is null)
                (content, error) = AnalysisResponseReader.Extract(body, settings.ResultField);
            var head = $"HTTP {status?.ToString() ?? "-"} {statusText} · {elapsed.TotalSeconds:0.0} sn";
            if (error is not null)
                ShowTest($"✕ {head}\n{error}" + (body.Length > 0 ? $"\n\nYanıt:\n{Shorten(AnalysisResponseReader.Pretty(body))}" : ""), isError: true);
            else
                ShowTest($"✓ {head}\nSonuç alanı okundu:\n{Shorten(content!)}", isError: false);
        }
        catch (Exception ex)
        {
            ShowTest($"✕ Gönderilemedi: {ex.Message}", isError: true);
        }
        finally
        {
            IsTesting = false;
        }
    }

    private static string Shorten(string text) => text.Length > 1500 ? text[..1500] + "\n…" : text;

    private void ShowTest(string text, bool isError)
    {
        TestResult = text;
        TestResultIsError = isError;
    }
}

/// <summary>Analiz panelinde gösterilen satır.</summary>
public sealed class AnalysisLineViewModel(AnalysisLine line)
{
    public string? Key { get; } = line.Key;

    public string Value { get; } = line.Value;

    public bool IsHeader { get; } = line.IsHeader;

    public bool HasKey => Key is not null && !IsHeader;

    public bool HasValue => !IsHeader;

    public Avalonia.Thickness Indent { get; } = new(line.Depth * 12, line.IsHeader ? 6 : 2, 0, 2);
}

public static class AnalysisColors
{
    /// <summary>true → kırmızı (hata), false → yeşil.</summary>
    public static readonly Avalonia.Data.Converters.FuncValueConverter<bool, Avalonia.Media.IBrush> ErrorOrOk =
        new(isError => isError ? new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#E53935"))
            : new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#43A047")));
}
