using System.IO.Compression;
using System.Text.Json;
using CollectionMaxxing.Application.Evals;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CollectionMaxxing.Infrastructure.Evals;

/// <summary>
/// A phone run's recorded provider answers (<see cref="EvalAnswerRecording"/>) as <c>latest-answers.json.gz</c> in <c>Evals:ResultsPath</c>, beside
/// <c>latest-inputs.json</c> (the readings they belong to), plus a dated copy named like the run's dated result with <c>-answers.json.gz</c> (so it travels with the run),
/// and the counts of the last scoring in <c>latest-replay.json</c>. It holds provider cache keys and public provider answer bodies and nothing else: no header, key or photo.
/// The file is gzip over JSON (provider answers are repetitive text, so it shrinks several times), written whole to a temp name and moved into place, with
/// the answers in a fixed order so the same recording is always the same bytes. A file is only rewritten when the scoring added an answer.
/// </summary>
public sealed class FileEvalAnswerRecordings(IOptions<EvalsOptions> options, ILogger<FileEvalAnswerRecordings> logger) : IEvalAnswerRecordings
{
    private const string LatestFile = "latest-answers.json.gz";
    private const string DatedSuffix = "-answers.json.gz";
    private const string ReplayFile = "latest-replay.json";
    private const int FormatVersion = 1;
    private const long MaxCompressedBytes = 256L * 1024 * 1024;
    private const long MaxExpandedBytes = 1024L * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public bool IsConfigured => Folder() is not null;

    public EvalAnswerRecording? Load(string runId)
    {
        if (Folder() is not { } folder)
        {
            return null;
        }

        try
        {
            var path = Path.Combine(folder, LatestFile);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxCompressedBytes)
            {
                return null;
            }

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new GZipStream(file, CompressionMode.Decompress);
            using var capped = new CappedStream(zip, MaxExpandedBytes);
            var document = JsonSerializer.Deserialize<RecordingFile>(capped, Json);
            if (document is null || document.Version != FormatVersion || document.RunId != runId || document.Answers is null)
            {
                return null;
            }

            return new EvalAnswerRecording(
                document.RunId,
                document.ReadAt,
                EvalRecordingOrigin.Replay,
                document.Answers.Where(a => a.Provider is not null && a.Key is not null).Select(a => new EvalRecordedAnswer(a.Provider!, a.Key!, a.Payload)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            logger.LogWarning("The recording of the eval run's provider answers could not be read ({Failure}); the re-score records afresh.", exception.GetType().Name);
            return null;
        }
    }

    public async Task SaveAsync(EvalAnswerRecording recording, CancellationToken cancellationToken)
    {
        var folder = Folder() ?? throw new InvalidOperationException("Evals:ResultsPath is not set.");
        Directory.CreateDirectory(folder);
        var latest = Path.Combine(folder, LatestFile);
        if (recording.Count > 0 && (recording.Changed || !File.Exists(latest)))
        {
            var bytes = Compress(recording);
            await WriteWholeAsync(latest, bytes, cancellationToken);
            await KeepDatedCopyAsync(folder, recording, bytes, cancellationToken);
        }

        await WriteWholeAsync(Path.Combine(folder, ReplayFile), JsonSerializer.SerializeToUtf8Bytes(new ReplayFileDoc(recording.RunId, recording.Stats), Json), cancellationToken);
    }

    private static byte[] Compress(EvalAnswerRecording recording)
    {
        using var output = new MemoryStream();
        using (var zip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        using (var writer = new Utf8JsonWriter(zip))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", FormatVersion);
            writer.WriteString("runId", recording.RunId);
            writer.WriteString("readAt", recording.ReadAt);
            writer.WriteStartArray("answers");
            foreach (var answer in recording.Answers())
            {
                writer.WriteStartObject();
                writer.WriteString("provider", answer.Provider);
                writer.WriteString("key", answer.Key);
                if (answer.Payload is null)
                {
                    writer.WriteNull("payload");
                }
                else
                {
                    writer.WriteString("payload", answer.Payload);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return output.ToArray();
    }

    private async Task KeepDatedCopyAsync(string folder, EvalAnswerRecording recording, byte[] bytes, CancellationToken cancellationToken)
    {
        try
        {
            var path = Path.Combine(folder, FileEvalInputs.DatedStem(folder, recording.RunId, recording.ReadAt) + DatedSuffix);
            await WriteWholeAsync(path, bytes, cancellationToken);
            Prune(folder, path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The dated copy of the eval run's provider answers could not be kept ({Failure}).", exception.GetType().Name);
        }
    }

    /// <summary>Keeps the copy just written plus the newest others, as many in all as <see cref="EvalsOptions.KeepDatedInputs"/> keeps of the readings.</summary>
    private void Prune(string folder, string justWritten)
    {
        var keepOthers = Math.Max(1, options.Value.KeepDatedInputs) - 1;
        var old = new DirectoryInfo(folder).EnumerateFiles("*" + DatedSuffix)
            .Where(f => !string.Equals(f.FullName, Path.GetFullPath(justWritten), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)
            .Skip(keepOthers)
            .ToList();
        foreach (var file in old)
        {
            try
            {
                file.Delete();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("An old dated copy of the eval run's provider answers could not be deleted ({Failure}).", exception.GetType().Name);
            }
        }
    }

    private static async Task WriteWholeAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
            await EvalFileIo.MoveReplaceAsync(temp, path, cancellationToken);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private string? Folder() =>
        options.Value.Enabled && !string.IsNullOrWhiteSpace(options.Value.ResultsPath) ? Path.GetFullPath(options.Value.ResultsPath) : null;

    private sealed record RecordingFile(int Version, string? RunId, DateTimeOffset ReadAt, List<AnswerRow>? Answers);

    private sealed record AnswerRow(string? Provider, string? Key, string? Payload);

    private sealed record ReplayFileDoc(string RunId, EvalReplayStats Last);

    /// <summary>Stops a read that would expand past a limit, so a file that is a decompression bomb cannot fill the PC's memory.</summary>
    private sealed class CappedStream(Stream inner, long limit) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            _read += read;
            return _read > limit ? throw new InvalidDataException("The recording expands past its limit.") : read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
