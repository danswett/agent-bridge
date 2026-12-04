using System.Text.Json;
using AgentBridge.Protocol;
using Xunit;

public class AnswerTests
{
    static readonly DateTimeOffset At = new(2026, 10, 28, 14, 0, 0, TimeSpan.Zero);

    static Question Form(params Field[] fields) => new() { Id = "q1", Kind = QuestionKind.Form, Message = "Pick", Fields = fields, AskedAt = At };

    static Field Choice(string name, bool other = false, bool required = true) => new()
    {
        Name = name,
        Type = FieldType.Choice,
        Options = [new("a", "A (Recommended)"), new("b")],
        AllowOther = other ? true : null,
        Required = required ? true : null,
    };

    static AnswerRequest Answer(string fieldsJson) => new()
    {
        Id = "s1",
        Question = "q1",
        Request = "r1",
        Fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(fieldsJson),
    };

    static Field Number(FieldConstraints limits) => new() { Name = "n", Type = FieldType.Number, Constraints = limits };

    static JsonElement Num(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    // #766: numbers far apart in size are ordered by their magnitude, never multiplied out, so a
    // vast exponent is answered at once rather than building a number of a billion digits.
    [Fact]
    public void Number_constraints_hold_exactly_for_numbers_of_any_size()
    {
        var q = Form(Number(new FieldConstraints { Maximum = Num("10"), MultipleOf = Num("2") }));
        Assert.Equal("\"n\": must be at most 10", Answers.Check(q, Answer("""{"n":1e999999999}""")));
        Assert.Equal("\"n\": must be a multiple of 2", Answers.Check(q, Answer("""{"n":1e-999999999}""")));
        Assert.Null(Answers.Check(q, Answer("""{"n":-2e999999999}""")));
        // Past any exponent a schema means, it is not compared at all.
        Assert.Equal("\"n\": its limits cannot be checked here; answer it at the machine", Answers.Check(q, Answer("""{"n":1e99999999999}""")));
        Assert.Equal("\"n\": must be a multiple of 3", Answers.Check(Form(Number(new FieldConstraints { MultipleOf = Num("3") })), Answer("""{"n":1e999999999}""")));
        Assert.Null(Answers.Check(Form(Number(new FieldConstraints { MultipleOf = Num("0.001") })), Answer("""{"n":12.345}""")));
    }

    // A client that was sent a bound it cannot read refuses rather than guessing past it.
    [Fact]
    public void A_bound_that_is_not_a_number_is_answered_at_the_machine()
    {
        var q = Form(Number(new FieldConstraints { Minimum = JsonDocument.Parse("\"1\"").RootElement.Clone() }));
        Assert.Equal("\"n\": its limits cannot be checked here; answer it at the machine", Answers.Check(q, Answer("""{"n":5}""")));
    }

    [Fact]
    public void A_pattern_that_takes_too_long_is_answered_at_the_machine()
    {
        var q = Form(new Field { Name = "t", Type = FieldType.Text, Constraints = new FieldConstraints { Pattern = "^(a+)+$" } });
        Assert.Equal("\"t\": its limits cannot be checked here; answer it at the machine", Answers.Check(q, Answer($$"""{"t":"{{new string('a', 40)}}!"}""")));
    }

    // #908 before #766: words for an Other the machine cannot send yet are refused in the words
    // every client shows beside it, with its code, whatever limits the field also has; checked
    // against those first, they read as a limit the person could meet.
    [Fact]
    public void Other_the_machine_cannot_send_yet_is_refused_in_its_own_words_before_the_fields_limits()
    {
        var field = Choice("answer") with { OtherUnavailable = AnswerReasons.OtherNotSendable, Constraints = new FieldConstraints { MaxLength = 2, Pattern = "^[a-z]+$" } };

        var reason = Answers.Check(Form(field), Answer("""{"answer":{"other":"DuckDB, embedded"}}"""));

        Assert.Equal(AnswerReasons.Text(AnswerReasons.OtherNotSendable), reason);
        Assert.Equal(AnswerReasons.OtherNotSendable, AnswerReasons.Code(reason!));
        Assert.Null(Answers.Check(Form(field), Answer("""{"answer":"b"}""")));
    }

    // #1123: a reset form's code is said on a retired answer only. It is no field's
    // OtherUnavailable, and no refusal's reason is read back as it.
    [Fact]
    public void The_form_reset_code_says_the_answer_was_not_delivered_and_is_never_a_fields_reason()
    {
        Assert.True(AnswerReasons.Known(AnswerReasons.FormReset));
        Assert.Equal("The session moved on from this question. Your answer was not delivered.", AnswerReasons.Text(AnswerReasons.FormReset));
        Assert.Null(AnswerReasons.Code(AnswerReasons.Text(AnswerReasons.FormReset)));
        Assert.False(AnswerReasons.OnField(AnswerReasons.FormReset));
        var field = Choice("answer") with { OtherUnavailable = AnswerReasons.FormReset };
        Assert.NotEqual(AnswerReasons.Text(AnswerReasons.FormReset), Answers.Check(Form(field), Answer("""{"answer":{"other":"DuckDB, embedded"}}""")));
    }

    [Fact]
    public void A_prompt_marked_for_the_machine_takes_no_answer_however_well_formed()
    {
        var q = Form(Choice("answer")) with { AnswerAtMachine = true };
        Assert.Equal("this prompt can only be answered at the machine", Answers.Check(q, Answer("""{"answer":"a"}""")));
        Assert.Contains("\"answerAtMachine\":true", JsonSerializer.Serialize(q, ProtocolJson.Options));
        Assert.DoesNotContain("answerAtMachine", JsonSerializer.Serialize(Form(Choice("answer")), ProtocolJson.Options));
    }

    [Fact]
    public void A_choice_takes_one_of_its_option_values_and_nothing_else()
    {
        var q = Form(Choice("answer"));
        Assert.Null(Answers.Check(q, Answer("""{"answer":"a"}""")));
        Assert.Contains("not one of the choices", Answers.Check(q, Answer("""{"answer":"A (Recommended)"}""")));
        Assert.Contains("no other answer", Answers.Check(q, Answer("""{"answer":{"other":"c"}}""")));
    }

    [Fact]
    public void Other_text_is_accepted_only_where_the_field_allows_it_and_must_say_something()
    {
        var q = Form(Choice("answer", other: true));
        Assert.Null(Answers.Check(q, Answer("""{"answer":{"other":"neither, use c"}}""")));
        Assert.Contains("empty", Answers.Check(q, Answer("""{"answer":{"other":"  "}}""")));
        var tooLong = JsonSerializer.Serialize(new { answer = new { other = new string('x', Limits.AnswerText + 1) } });
        Assert.Contains("longer than 16 KiB", Answers.Check(q, Answer(tooLong)));
    }

    [Fact]
    public void A_multi_choice_takes_a_list_with_at_most_one_other()
    {
        var q = Form(new Field { Name = "pick", Type = FieldType.Multi, Options = [new("a"), new("b")], AllowOther = true });
        Assert.Null(Answers.Check(q, Answer("""{"pick":["a","b",{"other":"c"}]}""")));
        Assert.Contains("at most one other", Answers.Check(q, Answer("""{"pick":[{"other":"c"},{"other":"d"}]}""")));
        Assert.Contains("expected a list", Answers.Check(q, Answer("""{"pick":"a"}""")));
    }

    // Owner decision (Nov 23): a required multi-select needs at least one choice, for every agent. An optional one may
    // still be empty (a Copilot list's minItems then decides, host-answers.md).
    [Fact]
    public void A_required_multi_takes_at_least_one_choice_and_an_optional_one_may_be_empty()
    {
        var required = Form(new Field { Name = "pick", Type = FieldType.Multi, Options = [new("a"), new("b")], Required = true });
        Assert.Equal("\"pick\" needs an answer", Answers.Check(required, Answer("""{"pick":[]}""")));
        Assert.Null(Answers.Check(required, Answer("""{"pick":["a"]}""")));
        var withOther = Form(new Field { Name = "pick", Type = FieldType.Multi, Options = [new("a")], AllowOther = true, Required = true });
        Assert.Null(Answers.Check(withOther, Answer("""{"pick":[{"other":"c"}]}""")));
        var optional = Form(new Field { Name = "pick", Type = FieldType.Multi, Options = [new("a"), new("b")] });
        Assert.Null(Answers.Check(optional, Answer("""{"pick":[]}""")));
    }

    [Fact]
    public void Booleans_numbers_and_text_must_have_their_own_json_type()
    {
        var q = Form(
            new Field { Name = "ok", Type = FieldType.Boolean },
            new Field { Name = "n", Type = FieldType.Number },
            new Field { Name = "t", Type = FieldType.Text });
        Assert.Null(Answers.Check(q, Answer("""{"ok":true,"n":3,"t":"hi"}""")));
        Assert.Contains("true or false", Answers.Check(q, Answer("""{"ok":"true"}""")));
        Assert.Contains("a number", Answers.Check(q, Answer("""{"n":"3"}""")));
        Assert.Contains("expected text", Answers.Check(q, Answer("""{"t":3}""")));
    }

    [Fact]
    public void Required_fields_must_be_answered_and_unknown_fields_are_refused()
    {
        var q = Form(Choice("answer"), Choice("extra", required: false));
        Assert.Null(Answers.Check(q, Answer("""{"answer":"b"}""")));
        Assert.Contains("needs an answer", Answers.Check(q, Answer("""{"extra":"a"}""")));
        Assert.Contains("no field \"nope\"", Answers.Check(q, Answer("""{"answer":"a","nope":1}""")));
    }

    // HA retirement row 17: one native form carrying every field type, answered by name as one answer. The
    // PWA mirrors this case in pwa/test/unit/answers.test.mjs, so the host and the app read it the same way.
    static Question FiveTypes() => Form(
        new Field { Name = "colour", Type = FieldType.Choice, Options = [new("red"), new("green")], Required = true },
        new Field { Name = "toppings", Type = FieldType.Multi, Options = [new("x"), new("y"), new("z")], Required = true },
        new Field { Name = "enabled", Type = FieldType.Boolean, Required = true },
        new Field { Name = "notes", Type = FieldType.Text, Required = true },
        new Field { Name = "count", Type = FieldType.Number, Required = true });

    static AnswerRequest Five(Action<Dictionary<string, object?>>? change = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["colour"] = "red", ["toppings"] = new[] { "x", "z" }, ["enabled"] = true, ["notes"] = "héllo – 日本語 ✓", ["count"] = 3,
        };
        change?.Invoke(fields);
        return Answer(JsonSerializer.Serialize(fields));
    }

    [Fact]
    public void A_form_with_one_field_of_each_of_the_five_types_is_answered_whole_by_name_and_each_field_is_checked_on_its_own()
    {
        var q = FiveTypes();
        Assert.Null(Answers.Check(q, Five()));

        // Each field left out is named, and none is optional.
        foreach (var name in new[] { "colour", "toppings", "enabled", "notes", "count" })
        {
            var problem = Answers.Check(q, Five(f => f.Remove(name)));
            Assert.Contains($"\"{name}\"", problem);
            Assert.Contains("needs an answer", problem);
        }

        // Each field refuses a value of another kind, and the problem names the field at fault.
        Assert.Contains("not one of the choices", Answers.Check(q, Five(f => f["colour"] = "blue")));
        Assert.Contains("no other answer", Answers.Check(q, Five(f => f["colour"] = new { other = "c" })));
        Assert.Contains("expected a list", Answers.Check(q, Five(f => f["toppings"] = "x")));
        Assert.Contains("not one of the choices", Answers.Check(q, Five(f => f["toppings"] = new[] { "x", "w" })));
        Assert.Contains("true or false", Answers.Check(q, Five(f => f["enabled"] = "true")));
        Assert.Contains("expected text", Answers.Check(q, Five(f => f["notes"] = 3)));
        Assert.Contains("a number", Answers.Check(q, Five(f => f["count"] = "3")));

        // A name the form does not have is refused, whatever else is right.
        Assert.Contains("no field \"nope\"", Answers.Check(q, Five(f => f["nope"] = 1)));
    }

    [Fact]
    public void A_question_without_fields_takes_non_empty_text_and_one_with_fields_takes_no_text()
    {
        var plain = Form();
        Assert.Null(Answers.Check(plain, new AnswerRequest { Id = "s1", Question = "q1", Request = "r1", Text = "ship it" }));
        Assert.Contains("empty", Answers.Check(plain, new AnswerRequest { Id = "s1", Question = "q1", Request = "r1", Text = " " }));
        Assert.Contains("not fields", Answers.Check(plain, Answer("""{"answer":"a"}""")));
        Assert.Contains("not a text answer", Answers.Check(Form(Choice("answer")), new AnswerRequest { Id = "s1", Question = "q1", Request = "r1", Text = "a" }));
    }

    // The client-reported card target (owner decision on #4044) has its own cap and is outside the 16 KiB answer budget: it neither makes
    // a fitting answer too large nor lets an oversized one through.
    static int RequestBytes(AnswerRequest a) => JsonSerializer.SerializeToUtf8Bytes(a, ProtocolJson.Options).Length;

    static AnswerRequest AtTheBudget(int lastFieldLength, string? card)
    {
        var fields = new Dictionary<string, JsonElement>();
        foreach (var i in Enumerable.Range(0, 3)) { fields[$"t{i}"] = JsonDocument.Parse($"\"{new string('x', Limits.AnswerRequest / 4)}\"").RootElement.Clone(); }
        fields["t3"] = JsonDocument.Parse($"\"{new string('x', lastFieldLength)}\"").RootElement.Clone();
        return new AnswerRequest { Id = "s1", Question = "q1", Request = "r1", Fields = fields, CardTarget = card };
    }

    [Fact]
    public void The_card_target_is_outside_the_16_KiB_answer_budget()
    {
        var form = Form(Enumerable.Range(0, 4).Select(i => new Field { Name = $"t{i}", Type = FieldType.Text }).ToArray());
        var largest = Enumerable.Range(1, Limits.AnswerText).Last(n => RequestBytes(AtTheBudget(n, null)) <= Limits.AnswerRequest);
        var card = new string('c', Limits.CardTarget);
        Assert.True(RequestBytes(AtTheBudget(largest, card)) > Limits.AnswerRequest, "the fixture must only fit because the card target is left out");

        Assert.Null(Answers.Check(form, AtTheBudget(largest, null)));
        Assert.Null(Answers.Check(form, AtTheBudget(largest, card)));
        Assert.Contains($"larger than {Limits.AnswerRequest / 1024} KiB", Answers.Check(form, AtTheBudget(largest + 1, null)));
        Assert.Contains($"larger than {Limits.AnswerRequest / 1024} KiB", Answers.Check(form, AtTheBudget(largest + 1, card)));
    }

    [Fact]
    public void The_card_target_never_changes_whether_an_answer_is_acceptable()
    {
        var form = Form(Choice("answer"));
        var plain = Answer("""{"answer":"a"}""");
        foreach (var card in new[] { "", "s1", new string('c', Limits.CardTarget), new string('c', 5000), "line\nbreak" })
        { Assert.Equal(Answers.Check(form, plain), Answers.Check(form, plain with { CardTarget = card })); }
        Assert.Equal(64, Limits.CardTarget);
    }
    [Fact]
    public void A_request_over_16_KiB_is_refused_even_when_each_text_is_within_its_own_limit()
    {
        var fields = Enumerable.Range(0, 5).Select(i => new Field { Name = $"t{i}", Type = FieldType.Text }).ToArray();
        var text = new string('x', Limits.AnswerRequest / 4);
        var each = JsonSerializer.Serialize(fields.ToDictionary(f => f.Name, _ => text));

        Assert.Contains($"larger than {Limits.AnswerRequest / 1024} KiB", Answers.Check(Form(fields), Answer(each)));
        Assert.Null(Answers.Check(Form(fields.Take(3).ToArray()), Answer(JsonSerializer.Serialize(fields.Take(3).ToDictionary(f => f.Name, _ => text)))));
    }

    // #2752: a free-text answer is as long as a reply, so a person can paste diagnostics; the request budget is that text plus a named envelope for the ids and flags around it.
    [Fact]
    public void The_free_text_limit_is_the_reply_limit_and_the_request_budget_is_that_plus_the_envelope()
    {
        Assert.Equal((Limits.ReplyText, 16 * 1024), (Limits.AnswerText, Limits.AnswerText));
        Assert.Equal(Limits.AnswerText + Limits.AnswerEnvelope, Limits.AnswerRequest);
    }

    static AnswerRequest TextAnswer(int bytes) => new() { Id = "s1", Question = "q1", Request = "r1", Text = new string('x', bytes) };

    [Fact]
    public void A_free_text_answer_of_exactly_16_KiB_is_accepted_and_one_byte_more_is_refused_naming_the_limit()
    {
        Assert.Null(Answers.Check(Form(), TextAnswer(Limits.AnswerText)));
        Assert.Equal("the answer is longer than 16 KiB", Answers.Check(Form(), TextAnswer(Limits.AnswerText + 1)));
        var other = Form(Choice("answer", other: true));
        Assert.Null(Answers.Check(other, Answer(JsonSerializer.Serialize(new { answer = new { other = new string('x', Limits.AnswerText) } }))));
    }

    [Fact]
    public void A_maximum_answer_with_a_256_character_session_and_question_id_and_the_flags_fits_the_request_budget_and_would_not_without_the_envelope()
    {
        var biggest = new AnswerRequest { Id = new string('i', 256), Question = new string('q', 256), Request = Guid.NewGuid().ToString(), Text = new string('x', Limits.AnswerText), Progress = true };

        Assert.True(RequestBytes(biggest) <= Limits.AnswerRequest);
        Assert.True(RequestBytes(biggest) > Limits.AnswerText);
        Assert.Null(Answers.Check(Form(), biggest));
    }

    [Fact]
    public void A_truncated_question_is_never_answered_remotely()
    {
        var q = Form(Choice("answer")) with { Truncated = true };
        Assert.Contains("answer it at the machine", Answers.Check(q, Answer("""{"answer":"a"}""")));
    }

    [Fact]
    public void An_outcome_from_a_newer_host_reads_as_unconfirmed_never_as_delivered()
    {
        var result = JsonSerializer.Deserialize<AnswerResult>("""{"outcome":"queued","reason":"later"}""", ProtocolJson.Options)!;
        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Equal("""{"outcome":"delivered"}""", JsonSerializer.Serialize(new AnswerResult(AnswerOutcome.Delivered), ProtocolJson.Options));
    }
}
