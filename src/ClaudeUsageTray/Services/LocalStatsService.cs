using System.Buffers;
using System.Text.Json;
using ClaudeUsageTray.Models;

namespace ClaudeUsageTray.Services;

public sealed record EffortCount(string Effort, int Count);

public sealed record ModelStat(
    string ModelId,
    string Display,
    int Requests,
    long OutputTokens,
    long TotalTokens,
    double Share,
    IReadOnlyList<EffortCount> Efforts)
{
    public EffortCount? TopEffort => Efforts.Count > 0 ? Efforts[0] : null;
    public bool IsFable => ModelNames.IsFable(ModelId);
}

public sealed record LocalSummary(
    bool Available,
    int Requests,
    long OutputTokens,
    long TotalTokens,
    IReadOnlyList<ModelStat> Models,
    IReadOnlyList<int> DailyRequests,
    ModelStat? Fable,
    DateTimeOffset? LastActivity)
{
    public static readonly LocalSummary Empty = new(false, 0, 0, 0, [], [], null, null);
}

/// <summary>
/// Reads Claude Code's local session transcripts (~/.claude/projects/**/*.jsonl) to learn which
/// models and effort levels you actually use. Files are read incrementally (only bytes appended
/// since the last scan) with a forward-only UTF-8 JSON reader, keeping ~40 bytes per request.
/// </summary>
internal sealed class LocalStatsService
{
    private const int RetentionDays = 31;

    private struct Ev
    {
        public ulong Id;         // hash of the API message id (dedupe)
        public long Ts;          // unix seconds
        public ushort Model;
        public byte Effort;
        public long Output;
        public long Total;
    }

    private sealed class FileState { public long Offset; }

    private readonly object _gate = new();
    private readonly List<Ev> _events = new(1024);
    private readonly Dictionary<ulong, int> _byMessage = new();
    private readonly Dictionary<string, FileState> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _models = [];
    private readonly Dictionary<string, ushort> _modelIds = new(StringComparer.Ordinal);
    private readonly List<string> _efforts = [""];
    private readonly Dictionary<string, byte> _effortIds = new(StringComparer.Ordinal) { [""] = 0 };
    private DateTime _lastCompact = DateTime.UtcNow;
    private Task? _running;

    public bool Available { get; private set; }

    public static string ResolveRoot()
    {
        var custom = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(custom)) return custom;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
    }

    public Task RefreshAsync()
    {
        lock (_gate)
        {
            if (_running is { IsCompleted: false }) return _running;
            return _running = Task.Run(Scan);
        }
    }

    private void Scan()
    {
        var projects = Path.Combine(ResolveRoot(), "projects");
        if (!Directory.Exists(projects)) { Available = false; return; }
        Available = true;

        var cutoffWrite = DateTime.UtcNow.AddDays(-(RetentionDays + 1));
        var files = new List<FileInfo>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(projects, "*.jsonl", SearchOption.AllDirectories))
                files.Add(new FileInfo(path));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
        try
        {
            foreach (var fi in files)
            {
                FileState? state;
                lock (_gate)
                {
                    if (!_files.TryGetValue(fi.FullName, out state))
                    {
                        state = new FileState();
                        _files[fi.FullName] = state;
                        if (fi.LastWriteTimeUtc < cutoffWrite) { state.Offset = fi.Length; continue; } // nothing recent in here
                    }
                }
                if (fi.Length == state.Offset) continue;
                if (fi.Length < state.Offset) state.Offset = 0; // rewritten
                state.Offset = ReadFile(fi.FullName, state.Offset, ref buffer);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (DateTime.UtcNow - _lastCompact > TimeSpan.FromHours(6)) Compact();
    }

    private long ReadFile(string path, long offset, ref byte[] buffer)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            fs.Seek(offset, SeekOrigin.Begin);
            int filled = 0;
            long consumed = offset;
            while (true)
            {
                if (filled == buffer.Length)
                {
                    var bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    Buffer.BlockCopy(buffer, 0, bigger, 0, filled);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                }
                int n = fs.Read(buffer, filled, buffer.Length - filled);
                if (n == 0) break;
                filled += n;

                int start = 0;
                while (true)
                {
                    int nl = buffer.AsSpan(start, filled - start).IndexOf((byte)'\n');
                    if (nl < 0) break;
                    ProcessLine(buffer.AsSpan(start, nl));
                    start += nl + 1;
                    consumed += nl + 1;
                }
                if (start > 0)
                {
                    Buffer.BlockCopy(buffer, start, buffer, 0, filled - start);
                    filled -= start;
                }
            }
            return consumed; // a partially written last line is picked up next time
        }
        catch (IOException) { return offset; }
        catch (UnauthorizedAccessException) { return offset; }
    }

    private static ReadOnlySpan<byte> AssistantMarker => "\"type\":\"assistant\""u8;

    private void ProcessLine(ReadOnlySpan<byte> line)
    {
        if (line.IndexOf(AssistantMarker) < 0) return;
        try
        {
            var reader = new Utf8JsonReader(line);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return;

            bool isAssistant = false, isError = false;
            DateTimeOffset ts = default;
            string? effort = null, perTurn = null, model = null;
            ulong id = 0;
            long input = 0, output = 0, cacheRead = 0, cacheWrite = 0;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0) break;
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;

                if (reader.ValueTextEquals("type"u8))
                {
                    reader.Read();
                    isAssistant = reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("assistant"u8);
                    if (!isAssistant) return;
                }
                else if (reader.ValueTextEquals("timestamp"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String) reader.TryGetDateTimeOffset(out ts);
                }
                else if (reader.ValueTextEquals("effort"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String) effort = reader.GetString();
                }
                else if (reader.ValueTextEquals("perTurnEffort"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String) perTurn = reader.GetString();
                }
                else if (reader.ValueTextEquals("isApiErrorMessage"u8))
                {
                    reader.Read();
                    isError = reader.TokenType == JsonTokenType.True;
                }
                else if (reader.ValueTextEquals("message"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
                    int depth = reader.CurrentDepth;
                    while (reader.Read())
                    {
                        if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == depth) break;
                        if (reader.TokenType != JsonTokenType.PropertyName) continue;
                        if (reader.ValueTextEquals("id"u8))
                        {
                            reader.Read();
                            if (reader.TokenType == JsonTokenType.String) id = Fnv1a(reader.ValueSpan);
                        }
                        else if (reader.ValueTextEquals("model"u8))
                        {
                            reader.Read();
                            if (reader.TokenType == JsonTokenType.String) model = reader.GetString();
                        }
                        else if (reader.ValueTextEquals("usage"u8))
                        {
                            reader.Read();
                            if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
                            int ud = reader.CurrentDepth;
                            while (reader.Read())
                            {
                                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == ud) break;
                                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != ud + 1) continue;
                                if (reader.ValueTextEquals("input_tokens"u8)) { reader.Read(); input = ReadLong(ref reader); }
                                else if (reader.ValueTextEquals("output_tokens"u8)) { reader.Read(); output = ReadLong(ref reader); }
                                else if (reader.ValueTextEquals("cache_read_input_tokens"u8)) { reader.Read(); cacheRead = ReadLong(ref reader); }
                                else if (reader.ValueTextEquals("cache_creation_input_tokens"u8)) { reader.Read(); cacheWrite = ReadLong(ref reader); }
                                else { reader.Read(); reader.Skip(); }
                            }
                        }
                        else { reader.Read(); reader.Skip(); }
                    }
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            if (!isAssistant || isError || model is null || model.StartsWith('<')) return;
            if (ts == default || ts < DateTimeOffset.UtcNow.AddDays(-RetentionDays)) return;
            Add(id, ts, model, effort ?? perTurn, output, input + output + cacheRead + cacheWrite);
        }
        catch (JsonException) { /* malformed / truncated line */ }
    }

    private static long ReadLong(ref Utf8JsonReader r) =>
        r.TokenType == JsonTokenType.Number && r.TryGetInt64(out var v) ? v : 0;

    private static ulong Fnv1a(ReadOnlySpan<byte> s)
    {
        ulong h = 14695981039346656037UL;
        foreach (var b in s) { h ^= b; h *= 1099511628211UL; }
        return h;
    }

    private void Add(ulong id, DateTimeOffset ts, string model, string? effort, long output, long total)
    {
        lock (_gate)
        {
            if (!_modelIds.TryGetValue(model, out var mi))
            {
                mi = (ushort)_models.Count;
                _models.Add(model);
                _modelIds[model] = mi;
            }
            effort ??= "";
            if (!_effortIds.TryGetValue(effort, out var ei))
            {
                ei = (byte)Math.Min(_efforts.Count, 255);
                _efforts.Add(effort);
                _effortIds[effort] = ei;
            }
            var ev = new Ev { Id = id, Ts = ts.ToUnixTimeSeconds(), Model = mi, Effort = ei, Output = output, Total = total };

            // Claude Code writes one line per content block of the same API message: count it once.
            if (id != 0 && _byMessage.TryGetValue(id, out var idx))
            {
                var cur = _events[idx];
                cur.Output = Math.Max(cur.Output, output);
                cur.Total = Math.Max(cur.Total, total);
                _events[idx] = cur;
                return;
            }
            if (id != 0) _byMessage[id] = _events.Count;
            _events.Add(ev);
        }
    }

    private void Compact()
    {
        lock (_gate)
        {
            _lastCompact = DateTime.UtcNow;
            long cutoff = DateTimeOffset.UtcNow.AddDays(-RetentionDays).ToUnixTimeSeconds();
            int old = _events.Count(e => e.Ts < cutoff);
            if (old < _events.Count / 4) return;
            // ids of dropped events are forgotten; their source lines are already behind the file offsets
            var keep = _events.Where(e => e.Ts >= cutoff).ToList();
            _events.Clear();
            _events.AddRange(keep);
            _events.TrimExcess();
            _byMessage.Clear();
            _byMessage.TrimExcess();
            for (int i = 0; i < _events.Count; i++)
                if (_events[i].Id != 0) _byMessage[_events[i].Id] = i;
        }
    }

    public LocalSummary Summarize(TimeSpan range)
    {
        lock (_gate)
        {
            if (!Available && _events.Count == 0) return LocalSummary.Empty;
            var now = DateTimeOffset.Now;
            long from = now.Add(-range).ToUnixTimeSeconds();

            var perModel = new Dictionary<ushort, (int req, long outp, long total, Dictionary<byte, int> eff)>();
            int requests = 0; long output = 0, total = 0; long last = 0;
            var daily = new int[14];
            var today = now.Date;

            foreach (var e in _events)
            {
                if (e.Ts > last) last = e.Ts;
                var local = DateTimeOffset.FromUnixTimeSeconds(e.Ts).ToLocalTime();
                int dayIndex = 13 - (int)(today - local.Date).TotalDays;
                if (dayIndex is >= 0 and < 14) daily[dayIndex]++;

                if (e.Ts < from) continue;
                requests++; output += e.Output; total += e.Total;
                if (!perModel.TryGetValue(e.Model, out var agg)) agg = (0, 0, 0, new Dictionary<byte, int>());
                agg.req++; agg.outp += e.Output; agg.total += e.Total;
                agg.eff[e.Effort] = agg.eff.GetValueOrDefault(e.Effort) + 1;
                perModel[e.Model] = agg;
            }

            var models = perModel
                .Select(kv => new ModelStat(
                    _models[kv.Key],
                    ModelNames.Display(_models[kv.Key]),
                    kv.Value.req,
                    kv.Value.outp,
                    kv.Value.total,
                    requests == 0 ? 0 : (double)kv.Value.req / requests,
                    kv.Value.eff.OrderByDescending(x => x.Value).ThenByDescending(x => ModelNames.EffortRank(_efforts[x.Key]))
                        .Select(x => new EffortCount(_efforts[x.Key], x.Value)).ToList()))
                .OrderByDescending(m => m.Requests)
                .ToList();

            var fable = models.FirstOrDefault(m => m.IsFable);
            return new LocalSummary(true, requests, output, total, models, daily, fable,
                last == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(last).ToLocalTime());
        }
    }
}
