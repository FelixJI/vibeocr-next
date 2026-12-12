using System.ComponentModel;
using System.Runtime.CompilerServices;
using VibeOCR.Contracts.HttpV2;

namespace VibeOCR.App.Features.Batch;

public enum BatchItemState { Pending, Running, Completed, Failed, Cancelled, OwnershipUnknown }

public sealed class BatchItemViewModel(string path) : INotifyPropertyChanged
{
    private BatchItemState _state = BatchItemState.Pending;
    private RecognizeResponse? _result;
    private string? _error;
    private string? _pageRange;

    public event PropertyChangedEventHandler? PropertyChanged;
    public Guid Id { get; } = Guid.NewGuid();
    public string Path { get; } = System.IO.Path.GetFullPath(path);
    public string Name => System.IO.Path.GetFileName(Path);
    public BatchItemState State { get => _state; internal set => Set(ref _state, value); }
    public RecognizeResponse? Result { get => _result; internal set => Set(ref _result, value); }
    public string? Error { get => _error; internal set => Set(ref _error, value); }

    public string? PageRange { get => _pageRange; internal set => Set(ref _pageRange, value); }

    internal BatchPdfPages? PdfPages { get; set; }

    internal void Reset()
    {
        PdfPages = null;
        Result = null;
        Error = null;
        State = BatchItemState.Pending;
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

    internal bool Matches(BatchPdfSelection candidate, int[] pages, long? bytes, DateTime? writeTime) =>
        Selection == candidate && sourceBytes == bytes && sourceWriteTime == writeTime && SelectedPages.SequenceEqual(pages);
}
