using System.Text.Json;
using Jint;

namespace ALN.Tests;

/// <summary>
/// The signal graph's layout, executed rather than merely parsed.
///
/// The asset tests next door already prove the files parse and that their imports resolve — that catches a
/// typo, not a wrong answer. <c>layout()</c> is the half of the page that decides which lane a record belongs
/// to, whether two things that were in flight at the same time share a slot, and whether a row whose parent
/// is outside the page becomes a root. Those are answers, not syntax, so they are checked here: the module is
/// loaded into the same Jint engine the scripting module uses, with the <c>export</c> keywords lifted (no
/// browser is involved, and no bundler gets installed for a test).
///
/// What this can NOT check: the renderer. <c>render.js</c> needs a DOM, so its geometry, its virtual range
/// and its scrolling are unverified here — say so rather than implying otherwise.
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
    /// Seven records that between them cover the four decisions: a lane taken from an address, a lane taken
    /// from a bare word, a record with nobody to point at, two intervals that overlap, a parent that is on the
    /// page, and a parent that is not.
    /// </summary>
    private const string Records = """
        [
          {"sequence":1,"id":"a1","at":"2026-11-16T10:00:00.900Z","level":"Info","group":"session","name":"s-1",
           "step":"11111111-1111-1111-1111-111111111111","from":"session#a","to":"model:p1",
           "mechanism":"session.turn","outcome":"ok","durationMs":900,"parent":null,"detail":null},
          {"sequence":2,"id":"a2","at":"2026-11-16T10:00:00.500Z","level":"Info","group":"session","name":"p1",
           "step":"11111111-1111-1111-1111-111111111111","from":"session#a","to":"model:p1",
           "mechanism":"model.request","outcome":"ok","durationMs":300,"parent":"a1","detail":null},
          {"sequence":3,"id":"m1","at":"2026-11-16T10:00:00.950Z","level":"Warn","group":"module","name":"aln.documents",
           "step":"11111111-1111-1111-1111-111111111111","from":"aln.documents@adapter.file#f-1","to":"",
           "mechanism":"log","outcome":"warn","durationMs":0,"parent":"a1","detail":{"message":"slow"}},
          {"sequence":4,"id":"c1","at":"2026-11-16T10:00:01.000Z","level":"Warn","group":"capability","name":"model.complete",
           "step":"11111111-1111-1111-1111-111111111111","from":"aln.documents@adapter.file#f-1","to":"model",
           "mechanism":"call","outcome":"denied","durationMs":5,"parent":"m1","detail":null},
          {"sequence":5,"id":"s1","at":"2026-11-16T10:00:01.050Z","level":"Info","group":"schedule","name":"beat",
           "step":"22222222-2222-2222-2222-222222222222","from":"","to":"",
           "mechanism":"schedule.due","outcome":"ok","durationMs":0,"parent":null,"detail":null},
          {"sequence":6,"id":"a3","at":"2026-11-16T10:00:01.100Z","level":"Info","group":"session","name":"s-1",
           "step":"11111111-1111-1111-1111-111111111111","from":"session#a","to":"model:p1",
           "mechanism":"session.adopt","outcome":"ok","durationMs":0,"parent":"a1","detail":null},
          {"sequence":7,"id":"a4","at":"2026-11-16T10:00:01.200Z","level":"Info","group":"session","name":"s-2",
           "step":"22222222-2222-2222-2222-222222222222","from":"session#b","to":"model:p1",
           "mechanism":"session.turn","outcome":"ok","durationMs":0,"parent":"outside-the-page","detail":null}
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

    [Fact]
    public void Lanes_come_from_the_addresses_and_overlapping_work_gets_its_own_slot()
    {
        var result = Run("var L = layout(" + Records + "); JSON.stringify(L.lanes.map(function (lane) {" +
                         " return { key: lane.key, label: lane.label, slots: lane.slotCount, priority: lane.priority };" +
                         "}))");

        var keys = result.EnumerateArray().Select(lane => lane.GetProperty("key").GetString()).ToArray();
        // "session#a" is an address; "model:p1" is a bare address nobody prefixed with a type; "schedule" is
        // a group standing in for a record that named no participant at all.
        Assert.Contains("session#a", keys);
        Assert.Contains("model:p1", keys);
        Assert.Contains("schedule", keys);
        Assert.Contains("aln.documents@adapter.file#f-1", keys);

        // Labels are what the column header prints: the instance part, not the type.
        var session = result.EnumerateArray().Single(lane => lane.GetProperty("key").GetString() == "session#a");
        Assert.Equal("a", session.GetProperty("label").GetString());
        var module = result.EnumerateArray().Single(lane => lane.GetProperty("key").GetString() == "aln.documents@adapter.file#f-1");
        Assert.Equal("aln.documents", module.GetProperty("label").GetString());

        // Two intervals in one lane that overlap in time: 900ms ending at .900 and 300ms ending at .500.
        Assert.Equal(2, session.GetProperty("slots").GetInt32());

        // The columns are ordered by group priority, never alphabetically by accident.
        var priorities = result.EnumerateArray().Select(lane => lane.GetProperty("priority").GetInt32()).ToArray();
        Assert.Equal(priorities.Order(), priorities);
        // session (1) sorts first and schedule (17) last: the graph reads in the order things happened, not
        // in the order the alphabet happens to place the addresses.
        Assert.Equal("session#a", keys[0]);
        Assert.Equal("schedule", keys[^1]);
    }

    [Fact]
    public void The_tree_is_the_parent_field_and_a_missing_parent_is_counted_not_invented()
    {
        var result = Run("var L = layout(" + Records + "); JSON.stringify({" +
                         " orphaned: L.orphaned," +
                         " height: L.height," +
                         " rows: L.rows.map(function (row) { return { id: row.id, laneIndex: row.laneIndex, slot: row.slot," +
                         "   startRow: row.startRow, parent: row.parentIndex, to: row.toIndex, children: row.children };" +
                         " })," +
                         " ancestors: ancestorsOf(L.rows, L.rows[5])," +
                         " descendants: descendantsOf(L.rows, L.rows[0])" +
                         "})");

        // One record names a parent the page does not have: it becomes a root and the page can say how many.
        Assert.Equal(1, result.GetProperty("orphaned").GetInt32());
        Assert.Equal(7 * 22, result.GetProperty("height").GetInt32());

        var rows = result.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal("a1", rows[0].GetProperty("id").GetString());
        // a2 and a3 both hang off a1, and their ids are the tree — no timestamp arithmetic decides it.
        Assert.Equal(0, rows[1].GetProperty("parent").GetInt32());
        Assert.Equal(0, rows[5].GetProperty("parent").GetInt32());
        Assert.Equal(-1, rows[6].GetProperty("parent").GetInt32());

        // a2, m1 and a3 all hang off a1 — the module note is a child of the dispatch that logged it, which is
        // exactly the nesting the graph draws. The tree is the parent field, not timestamp arithmetic.
        var childrenOfFirst = rows[0].GetProperty("children").EnumerateArray().Select(value => value.GetInt32()).ToArray();
        Assert.Equal(new[] { 1, 2, 5 }, childrenOfFirst);

        // The slot is per lane, so it is a lane-relative fact — the first two rows of "session#a" do not share it.
        Assert.Equal(0, rows[0].GetProperty("slot").GetInt32());
        Assert.Equal(1, rows[1].GetProperty("slot").GetInt32());
        // a3 is a zero-duration record written later, in the same lane, and reuses the first slot.
        Assert.Equal(0, rows[5].GetProperty("slot").GetInt32());

        // The bar of the capability call starts at the row boundary of the module note that preceded it: its
        // own row is 3, so a five-millisecond call that began at .995 starts at row 2.
        Assert.Equal(2, rows[3].GetProperty("startRow").GetInt32());

        // A denied call still points somewhere: "model" is a lane, even though nobody writes records from it.
        Assert.True(rows[3].GetProperty("to").GetInt32() >= 0);

        Assert.Equal(new[] { 0 }, result.GetProperty("ancestors").EnumerateArray().Select(value => value.GetInt32()).ToArray());
        // Breadth first, grandparents included: the capability call (3) is a child of the module note (2).
        Assert.Equal(new[] { 1, 2, 5, 3 }, result.GetProperty("descendants").EnumerateArray().Select(value => value.GetInt32()).ToArray());
    }
}
