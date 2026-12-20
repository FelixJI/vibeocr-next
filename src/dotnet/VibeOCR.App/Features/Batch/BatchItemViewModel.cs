using System.ComponentModel;
using System.Runtime.CompilerServices;
using VibeOCR.Contracts.HttpV2;

namespace VibeOCR.App.Features.Batch;

public enum BatchItemState { Pending, Running, Completed, Failed, Cancelled, OwnershipUnknown }

public sealed class BatchItemViewModel : INotifyPropertyChanged
{
    private readonly QueuedFile _file;

    internal BatchItemViewModel(QueuedFile file) => _file = file;
    internal QueuedFileKind Kind => _file.Kind;

    private BatchItemState _state = BatchItemState.Pending;
    private RecognizeResponse? _result;
    private string? _error;
    private string? _pageRange;

    public event PropertyChangedEventHandler? PropertyChanged;
    public Guid Id => _file.Id;
    public string Path => _file.Path;
    public string Name => _file.Name;
    public BatchItemState State { get => _state; internal set => Set(ref _state, value); }
    public RecognizeResponse? Result { get => _result; internal set => Set(ref _result, value); }
    public string? Error { get => _error; internal set => Set(ref _error, value); }

    public string? PageRange { get => _pageRange; internal set => Set(ref _pageRange, value); }

    internal BatchPdfPages? PdfPages { get; set; }

    internal void Reset()
    {
        ClearResults();
        Error = null;
        State = BatchItemState.Pending;
    }

    internal void ClearResults()
    {
        PdfPages = null;
        Result = null;
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

internal sealed record BatchPdfSelection(string Pipeline, OcrEngine? Engine, string Options, string? RuntimeSettings);

internal sealed class BatchPdfPages(BatchPdfSelection selection, int[] selectedPages, long? sourceBytes, DateTime? sourceWriteTime)
{
    internal BatchPdfSelection Selection { get; } = selection;
    internal int[] SelectedPages { get; } = selectedPages;
    internal SortedDictionary<int, RecognizeResponse> Succeeded { get; } = [];
    internal bool ProjectionPending { get; set; }

    internal bool MatchesSource(long? bytes, DateTime? writeTime) =>
        sourceBytes == bytes && sourceWriteTime == writeTime;
}
