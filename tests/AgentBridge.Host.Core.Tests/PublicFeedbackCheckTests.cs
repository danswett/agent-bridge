using System.Text.Json;
using AgentBridge.Host.Core.Diagnostics;
using Xunit;

// #7456: the fail-closed check on the feedback triage's exact final public text. One allowed sample, and a blocked sample for
// each rule naming its own code, so removing any rule fails its test.
public sealed class PublicFeedbackCheckTests
{
    static readonly string[] Denied = ["dswett", "Dana Example"];
    const string KnownId = "0f8fad5b-d9cb-469f-a165-70867728950e";

    const string Body = """
        ## Summary
        Version: 0.1.13747
        OS: Windows 11 x64
        Area: updates
        Reason: host-start-failed
        Symptom: app closes on start
        Exception: System.InvalidOperationException
        Count: 3

        ## Frames
        at AgentBridge.App.Core.AutoUpdater.TickAsync
        at AgentBridge.App.Core.HostConnection.ConnectAsync

        ## Report
        Report: fb-1234
        """;

    static string Text(string title = "App closes on start after an update", string body = Body, string[]? labels = null, string[]? repro = null,
        string reportId = "fb-1234", Action<Dictionary<string, object>>? change = null)
    {
        var fields = new Dictionary<string, object>
        {
            ["title"] = title,
            ["body"] = body.Replace("\r\n", "\n"),
            ["labels"] = labels ?? ["bug", "area:updates"],
            ["repro"] = repro ?? ["Install the previous release.", "Let it update to the next one.", "Open the app (it closes at once)."],
            ["reportId"] = reportId,
        };
        change?.Invoke(fields);
        return JsonSerializer.Serialize(fields);
    }

    static string? Check(string json) => PublicFeedbackCheck.Refusal(json, Denied, [KnownId]);

    [Fact]
    public void A_paraphrased_bug_of_fields_our_frames_and_generic_steps_is_allowed() => Assert.Null(Check(Text()));

    [Theory]
    [InlineData(@"Crash after opening C:\Users\someone\notes.txt", "path")]
    [InlineData("Crash after opening /home/someone/notes", "path")]
    [InlineData("See https://example.com/crash for details", "url")]
    [InlineData("Crash for someone@example.com", "email")]
    [InlineData("Crash in session 3f2504e0-4f89-11d3-9a0c-0305e82c3301", "foreign-guid")]
    [InlineData("The dialog said \"Something went wrong\"", "quoted-text")]
    [InlineData("> Something went wrong", "quoted-text")]
    [InlineData("Crash reported by dswett", "name")]
    [InlineData("Crash on dev-box1 after an update", "machine-name")]
    [InlineData("Crash on HOME-PC after an update", "machine-name")]
    [InlineData("Crash with ticket a8f3k29dk3m4n5p6q7", "opaque-token")]
    [InlineData("Crash in issue #42", "character")]
    public void A_title_carrying_private_or_quoted_text_is_blocked(string title, string code) => Assert.Equal(code, Check(Text(title)));

    // An alias nobody listed, a secret or anything encoded is not a reviewed word, wherever it is put: title, repro, labels, body values,
    // frames or exception types (two-family review of the first draft).
    [Theory]
    [InlineData("title", "Crash reported by evelyn")]
    [InlineData("title", "The password is correcthorsebatterystaple")]
    [InlineData("repro", "Enter c2VjcmV0")]
    [InlineData("label", "huntertwo")]
    [InlineData("body", "Symptom: password huntertwo")]
    [InlineData("body", "Reason: password-huntertwo")]
    [InlineData("body", "Area: evelyn")]
    [InlineData("body", "at AgentBridge.Passwordhuntertwo.Connect")]
    [InlineData("body", "Exception: AgentBridge.EvelynException")]
    public void A_word_not_on_the_reviewed_list_is_blocked_wherever_it_is(string where, string text) => Assert.Equal("unknown-word", Check(where switch
    {
        "title" => Text(text),
        "repro" => Text(repro: [text]),
        "label" => Text(labels: ["bug", text]),
        _ => Text(body: Body.Replace("Count: 3", text)),
    }));

    // Numbers: at most three digits in prose; a listed one is denied everywhere, the fixed fields included; the OS is its major only.
    [Fact]
    public void Numbers_never_carry_data()
    {
        Assert.Null(Check(Text(repro: ["Wait 30 seconds."])));
        Assert.Equal("unknown-word", Check(Text(repro: ["Enter 7319."])));
        Assert.Equal("unknown-word", Check(Text(repro: ["Enter 731 942."])));
        Assert.Equal("unknown-word", Check(Text(repro: ["Enter 731 - 942."])));
        string[] denied = ["7319"];
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(body: Body.Replace("Count: 3", "Count: 73-19")), denied, []));
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(body: Body.Replace("Count: 3", "Count: 7319")), denied, []));
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(body: Body.Replace("Version: 0.1.13747", "Version: 0.1.7319")), denied, []));
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(body: Body.Replace("Version: 0.1.13747", "Version: 0.1-preview73.19")), denied, []));
        Assert.Equal("body-line", Check(Text(body: Body.Replace("OS: Windows 11 x64", "OS: Windows 11.7319 x64"))));
        // Padded, or split across fields or lines (self-review of the rebased head).
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(body: Body.Replace("Count: 3", "Count: 07319")), denied, []));
        string[] longer = ["731942"];
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(body: Body.Replace("Count: 3", "Count: 731\nCount: 942")), longer, []));
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(repro: ["Wait 731 seconds.", "Wait 942 seconds."]), longer, []));
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(body: Body.Replace("Count: 3", "Count: 07\nCount: 31")), ["0731"], []));
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(body: Body.Replace("Count: 3", "Count: 00\nCount: 00")), ["0000"], []));
        // The earlier codes keep their order: quoted text in the title is named before a listed number in the body.
        Assert.Equal("quoted-text", PublicFeedbackCheck.Refusal(Text("The app said \"no\"", Body.Replace("Count: 3", "Count: 7319")), denied, []));
    }

    // A listed name is denied inside our identifiers too, where its parts run together (self-review of the rebased head).
    [Theory]
    [InlineData("Exception: System.MayException", "May")]
    [InlineData("at AgentBridge.App.MayConnect", "May")]
    [InlineData("at AgentBridge.App.DanaExampleOpen", "Dana Example")]
    public void A_listed_name_inside_an_identifier_is_blocked(string line, string name) =>
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(body: Body.Replace("Count: 3", line)), [name], []));

    [Fact]
    public void Body_values_and_labels_pass_the_privacy_rules_too()
    {
        Assert.Equal("name", Check(Text(body: Body.Replace("Symptom: app closes on start", "Symptom: dswett sees a crash"))));
        Assert.Equal("foreign-guid", Check(Text(labels: ["bug", "3f2504e0-4f89-11d3-9a0c-0305e82c3301"])));
        Assert.Equal("path", Check(Text("Open C:private.txt")));
    }

    [Theory]
    [InlineData("Crash in Sеttings")]          // Cyrillic e
    [InlineData("Crash at C：drive")]           // fullwidth colon
    [InlineData("Crash\u200b on start")]        // zero-width space
    [InlineData("Crash on start\u202e")]        // right-to-left override
    public void Unicode_lookalikes_and_invisible_characters_are_blocked(string title) => Assert.Equal("non-ascii", Check(Text(title)));

    [Fact]
    public void Repro_steps_pass_the_same_rules_as_the_title()
    {
        Assert.Equal("path", Check(Text(repro: ["Open the file at D:/work/plan.txt."])));
        Assert.Equal("name", Check(Text(repro: ["Ask Dana Example to restart."])));
        Assert.Equal("quoted-text", Check(Text(repro: ["Click `Restart`."])));
    }

    [Fact]
    public void A_known_id_passes_and_any_other_guid_blocks()
    {
        Assert.Null(Check(Text($"Crash in {KnownId}")));
        Assert.Equal("foreign-guid", Check(Text("Crash in 3F2504E04F8911D39A0C0305E82C3301")));
    }

    [Theory]
    [InlineData("Version: 0.1.13747 on my laptop", "body-line")]
    [InlineData("The user wrote that it crashed", "body-line")]
    [InlineData("at Contoso.Plugin.Run", "foreign-frame")]
    [InlineData(@"at AgentBridge.App.Core.Open(C:\temp)", "foreign-frame")]
    [InlineData("Exception: Contoso.SecretException", "body-line")]
    public void A_body_line_outside_the_fixed_fields_is_blocked(string line, string code) =>
        Assert.Equal(code, Check(Text(body: Body.Replace("Count: 3", line))));

    // #7449: a trailing newline is not part of a one-line value ($ would match before it).
    [Theory]
    [InlineData("title", "character")]
    [InlineData("label", "label")]
    [InlineData("repro", "character")]
    [InlineData("reportId", "report-id")]
    public void A_trailing_newline_is_blocked(string where, string code) => Assert.Equal(code, Check(where switch
    {
        "title" => Text("App closes on start\n"),
        "label" => Text(labels: ["bug", "area:updates\n"]),
        "repro" => Text(repro: ["Open the app.\n"]),
        _ => Text(reportId: "fb-1234\n"),
    }));

    // #7449: a known id is stripped before the word rules, so an entry that is not an id (a name, a word) is refused, not trusted.
    [Fact]
    public void A_known_id_that_is_not_an_id_is_refused()
    {
        Assert.Equal("known-id", PublicFeedbackCheck.Refusal(Text("Crash on start for evelyn"), Denied, ["evelyn"]));
        Assert.Equal("known-id", PublicFeedbackCheck.Refusal(Text(), Denied, [KnownId, KnownId + "\n"]));
        Assert.Null(PublicFeedbackCheck.Refusal(Text(), Denied, [KnownId, "fb-77", "3F2504E04F8911D39A0C0305E82C3301"]));
    }

    // #7449: an acronym part (IO) is one word, and the existing refusals inside identifiers still hold.
    [Fact]
    public void An_acronym_exception_name_is_allowed()
    {
        Assert.Null(Check(Text(body: Body.Replace("Count: 3", "Exception: System.IO.IOException"))));
        Assert.Equal("unknown-word", Check(Text(body: Body.Replace("Count: 3", "Exception: AgentBridge.EVELYNException"))));
        Assert.Equal("name", PublicFeedbackCheck.Refusal(Text(body: Body.Replace("Count: 3", "Exception: System.MAYException")), ["May"], []));
    }

    // #7449: a count is at most five digits; six is the shape of a one-time code.
    [Fact]
    public void A_count_is_at_most_five_digits()
    {
        Assert.Null(Check(Text(body: Body.Replace("Count: 3", "Count: 99999"))));
        Assert.Equal("body-line", Check(Text(body: Body.Replace("Count: 3", "Count: 123456"))));
    }

    [Theory]
    [InlineData("fb-1234", "Report: fb-9999")]
    [InlineData("dana-1234", "Report: dana-1234")]
    [InlineData("fb-0001", "Report: fb-0001")]
    [InlineData("fb-1234", "")]
    public void The_report_id_must_be_opaque_and_named_once(string reportId, string line) =>
        Assert.Equal("report-id", Check(Text(body: Body.Replace("Report: fb-1234", line), reportId: reportId)));

    [Fact]
    public void Lengths_labels_and_shape_fail_closed()
    {
        Assert.Equal("length", Check(Text(new string('a', PublicFeedbackCheck.TitleMax + 1))));
        Assert.Equal("length", Check(Text(repro: [.. Enumerable.Repeat("Open the app.", PublicFeedbackCheck.StepsMax + 1)])));
        Assert.Equal("label", Check(Text(labels: ["Bug Report"])));
        Assert.Equal("malformed", Check(Text(change: f => f["extra"] = "x")));
        Assert.Equal("malformed", Check(Text(change: f => f.Remove("repro"))));
        Assert.Equal("malformed", Check(Text(change: f => f["labels"] = "bug")));
        Assert.Equal("internal", Check("{not json"));
        Assert.Equal("internal", PublicFeedbackCheck.Refusal(Text(), null!, [KnownId]));
    }
}
