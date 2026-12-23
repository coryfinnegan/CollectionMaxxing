using CollectionMaxxing.Application.Evals;

namespace CollectionMaxxing.Application.Tests.Evals;

/// <summary>A golden folder that says one thing about every photo: its set and its truth file's text. Empty by default, so no photo is in it.</summary>
internal sealed class StubGoldenSet(string? set = null, string? truth = null) : IGoldenSet
{
    public bool IsAvailable => true;

    public IReadOnlyList<GoldenPhotoDto> List() => [];

    public GoldenImage? OpenImage(string id) => null;

    public string? SetOf(string id) => set;

    public string? ReadTruth(string id) => truth;

    public bool HasDraft(string id) => false;

    public GoldenAddResult Add(string goldenSet, string id, GoldenPhotoFormat format, ReadOnlyMemory<byte> content) => throw new NotSupportedException();

    public bool TryWriteDraft(string id, string json) => false;
}
