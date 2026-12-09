using System.Text.Json;
using Jint;

namespace ALN.Tests;

/// <summary>
/// The signal graph's layout, executed rather than merely parsed.
///
/// The asset tests next door already prove the files parse and that their imports resolve — that catches a
/// typo, not a wrong answer. <c>layout()</c> is the half of the page that decides which lane a record belongs
/// to, whether a span's two ends share one slot, and whether an open record without a close is reported as
/// running or as never closed. Those are answers, not syntax, so they are checked here: the module is loaded
/// into the same Jint engine the scripting module uses, with the <c>export</c> keywords lifted (no browser is
/// involved, and no bundler gets installed for a test).
///
/// What this can NOT check: the renderer. <c>render.js</c> needs a DOM, so its geometry, its virtual range and
/// its scrolling are unverified here — say so rather than implying otherwise.
/// </summary>
public sealed class SignalTraceLayoutTests
{
    private static string TraceModule() =>
        Path.Combine(Repo(), "src", "ALN.WebUi", "wwwroot", "js", "signals", "trace.js");

    private static string Repo()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ALN.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("ALN.slnx was not found above the test binaries.");
    }

    /// <summary>
    /// Eight records that between them cover the four decisions: a lane taken from an address, a lane taken
    /// from a bare word, an open/close pair that must share a slot, a point inside a span, and one span with no
    /// close at all.
    /// </summary>
    private const string Records = """
        [
          {"sequence":1,"id":"e1","type":"open","at":"2026-11-16T10:00:00.000Z","level":"Info","group":"event","name":"adapter.envelope",
           "step":"11111111-1111-1111-1111-111111111111","from":"adapter.file#f-1","to":"","mechanism":"event","outcome":"in-flight","durationMs":0,"parent":null,"detail":null},
          {"sequence":2,"id":"d1","type":"open","at":"2026-11-16T10:00:00.010Z","level":"Info","group":"dispatch","name":"edge",
           "step":"11111111-1111-1111-1111-111111111111","from":"adapter.file#f-1","to":"adapter.file#f-1","mechanism":"emit","outcome":"in-flight","durationMs":0,"parent":"e1","detail":null},
          {"sequence":3,"id":"c1","type":"open","at":"2026-11-16T10:00:00.020Z","level":"Info","group":"capability","name":"channel.accept",
           "step":"11111111-1111-1111-1111-111111111111","from":"aln.documents@adapter.file#f-1","to":"model","mechanism":"call","outcome":"in-flight","durationMs":0,"parent":"d1","detail":null},
          {"sequence":4,"id":"m1","type":"point","at":"2026-11-16T10:00:00.025Z","level":"Warn","group":"module","name":"aln.documents",
           "step":"11111111-1111-1111-1111-111111111111","from":"aln.documents@adapter.file#f-1","to":"","mechanism":"log","outcome":"warn","durationMs":0,"parent":"c1","detail":{"message":"slow"}},
          {"sequence":5,"id":"c1x","type":"close","at":"2026-11-16T10:00:00.030Z","level":"Info","group":"capability","name":"channel.accept",
           "step":"11111111-1111-1111-1111-111111111111","from":"aln.documents@adapter.file#f-1","to":"model","mechanism":"call","outcome":"ok","durationMs":10,"parent":"c1","detail":null},
          {"sequence":6,"id":"d1x","type":"close","at":"2026-11-16T10:00:00.040Z","level":"Info","group":"dispatch","name":"edge",
           "step":"11111111-1111-1111-1111-111111111111","from":"adapter.file#f-1","to":"adapter.file#f-1","mechanism":"emit","outcome":"ok","durationMs":30,"parent":"d1","detail":null},
          {"sequence":7,"id":"e1x","type":"close","at":"2026-11-16T10:00:00.050Z","level":"Info","group":"event","name":"adapter.envelope",
           "step":"11111111-1111-1111-1111-111111111111","from":"adapter.file#f-1","to":"","mechanism":"event","outcome":"ok","durationMs":50,"parent":"e1","detail":null},
          {"sequence":8,"id":"s1","type":"open","at":"2026-11-16T10:00:00.060Z","level":"Info","group":"session","name":"s-a",
           "step":"22222222-2222-2222-2222-222222222222","from":"session#a","to":"model:p1","mechanism":"session.turn","outcome":"in-flight","durationMs":0,"parent":null,"detail":null}
        ]
        """;

    private static JsonElement Run(string script)
    {
        // The module is loaded as a script with its `export` keywords lifted: ESM semantics are not what is
        // under test, and the declarations themselves are exactly what a module and a script share.
        var text = File.ReadAllText(TraceModule()).Replace("export ", string.Empty, StringComparison.Ordinal);
        var engine = new Engine();
        engine.Evaluate(text);
        var answer = engine.Evaluate(script).AsString();
        return JsonDocument.Parse(answer).RootElement.Clone();
    }

    /// <summary>The layout of the fixture, with "now" half a second after the last open and that span marked live.</summary>
    private static string Layout(params string[] extra) =>
        "var L = layout(" + Records + ", { nowMs: " +
        new DateTimeOffset(2026, 11, 16, 10, 0, 0, 560, TimeSpan.Zero).ToUnixTimeMilliseconds() +
        ", openIds: [\"s1\"] }); " + string.Join(" ", extra);

    [Fact]
    public void Lanes_come_from_the_addresses_and_a_span_pair_shares_one_slot()
    {
        var result = Run(Layout("JSON.stringify(L.lanes.map(function (lane) {" +
                               " return { key: lane.key, label: lane.label, slots: lane.slotCount, priority: lane.priority };" +
                               "}))"));

        var keys = result.EnumerateArray().Select(lane => lane.GetProperty("key").GetString()).ToArray();
        Assert.Contains("adapter.file#f-1", keys);
        Assert.Contains("aln.documents@adapter.file#f-1", keys);
        Assert.Contains("model", keys);
        Assert.Contains("session#a", keys);

        // Labels are what the column header prints: the instance part, or the package before '@'.
        var file = result.EnumerateArray().Single(lane => lane.GetProperty("key").GetString() == "adapter.file#f-1");
        Assert.Equal("f-1", file.GetProperty("label").GetString());
        var module = result.EnumerateArray().Single(lane => lane.GetProperty("key").GetString() == "aln.documents@adapter.file#f-1");
        Assert.Equal("aln.documents", module.GetProperty("label").GetString());

        // Two spans are open at once in that lane (the event and the edge under it), so the lane needs two slots —
        // and the fact that they are both openings, not interval overlaps, is what puts them there.
        Assert.Equal(2, file.GetProperty("slots").GetInt32());
        // The capability lane holds one span with a note inside it: still one slot.
        Assert.Equal(1, module.GetProperty("slots").GetInt32());

        var priorities = result.EnumerateArray().Select(lane => lane.GetProperty("priority").GetInt32()).ToArray();
        Assert.Equal(priorities.Order(), priorities);
    }

    [Fact]
    public void A_close_returns_to_the_slot_its_open_took_and_an_open_without_one_is_reported()
    {
        var result = Run(Layout("JSON.stringify({" +
                               " rows: L.rows.map(function (row) { return { id: row.id, type: row.type, slot: row.slot, laneIndex: row.laneIndex, parent: row.parentIndex, to: row.toIndex }; })," +
                               " spans: Array.from(L.spans.values())," +
                               " unclosed: L.unclosed.map(function (span) { return { id: span.id, status: span.status, ageMs: span.ageMs }; })," +
                               " tail: L.tail," +
                               " orphans: L.orphaned," +
                               " ancestors: ancestorsOf(L.rows, L.rows[3])," +
                               " descendants: descendantsOf(L.rows, L.rows[0])" +
                               "})"));

        var rows = result.GetProperty("rows").EnumerateArray().ToArray();
        // e1 opens slot 0, d1 opens under it in slot 1; the capability opens in its own lane at slot 0.
        Assert.Equal(0, rows[0].GetProperty("slot").GetInt32());
        Assert.Equal(1, rows[1].GetProperty("slot").GetInt32());
        Assert.Equal(0, rows[2].GetProperty("slot").GetInt32());
        // The module note lands in the deepest slot still open, which is the capability's.
        Assert.Equal(0, rows[3].GetProperty("slot").GetInt32());
        // Each close gives back exactly the slot its open took — that is the straight line.
        Assert.Equal(0, rows[4].GetProperty("slot").GetInt32());
        Assert.Equal(1, rows[5].GetProperty("slot").GetInt32());
        Assert.Equal(0, rows[6].GetProperty("slot").GetInt32());

        var spans = result.GetProperty("spans").EnumerateArray().ToArray();
        // Three paired spans plus the one that never closed: a sent open is a span even when nothing settles it.
        Assert.Equal(4, spans.Length);
        Assert.Equal(-1, spans.Single(span => span.GetProperty("id").GetString() == "s1").GetProperty("closeIndex").GetInt32());
        var capability = spans.Single(span => span.GetProperty("id").GetString() == "c1");
        Assert.Equal(2, capability.GetProperty("openIndex").GetInt32());
        Assert.Equal(4, capability.GetProperty("closeIndex").GetInt32());

        // One opening record has no close. It is live (the index still holds it), and the page is told how long
        // it has been open so it can draw the line to now instead of guessing.
        var hanging = Assert.Single(result.GetProperty("unclosed").EnumerateArray().ToArray());
        Assert.Equal("s1", hanging.GetProperty("id").GetString());
        Assert.Equal("live", hanging.GetProperty("status").GetString());
        Assert.Equal(500.0, hanging.GetProperty("ageMs").GetDouble(), 1);
        // The graph ends one row past the last record: that is where "still open" reaches.
        Assert.Equal(8, result.GetProperty("tail").GetInt32());
        // Every record in the fixture has a parent that is on the page (the closes point at their opens).
        Assert.Equal(0, result.GetProperty("orphans").GetInt32());

        Assert.Equal(new[] { 2, 1, 0 }, result.GetProperty("ancestors").EnumerateArray().Select(value => value.GetInt32()).ToArray());
        // Descendants of the event: its own close, the edge under it, the edge's close, the capability and its close
        // and the note — breadth first, closes included because they hang off the opening they settle.
        Assert.Equal(new[] { 1, 6, 2, 5, 3, 4 }, result.GetProperty("descendants").EnumerateArray().Select(value => value.GetInt32()).ToArray());
    }

    [Fact]
    public void A_record_with_no_type_is_a_point_so_an_older_file_still_draws()
    {
        // The one compatibility claim that matters here: nothing in the layout requires a type field to exist.
        var result = Run("var L = layout([" +
                         "{\"sequence\":1,\"id\":\"old\",\"at\":\"2026-11-16T10:00:00Z\",\"level\":\"Info\",\"group\":\"dispatch\"," +
                         " \"name\":\"edge\",\"step\":\"11111111-1111-1111-1111-111111111111\",\"from\":\"session#a\",\"to\":\"\"," +
                         " \"mechanism\":\"emit\",\"outcome\":\"ok\",\"durationMs\":4}" +
                         "]); JSON.stringify({ type: L.rows[0].type, spans: L.spans.size, unclosed: L.unclosed.length })");

        Assert.Equal("point", result.GetProperty("type").GetString());
        Assert.Equal(0, result.GetProperty("spans").GetInt32());
        Assert.Equal(0, result.GetProperty("unclosed").GetInt32());
    }
}
