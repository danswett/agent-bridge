using System.Text.Json;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class PhoneApprovalEvidenceCommandTests : IDisposable
{
    const string Phone = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    readonly string root = Path.Combine(Path.GetTempPath(), "phone-check-" + Guid.NewGuid().ToString("N"));
    string Profile => Path.Combine(root, "default");
    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = AuditCommands.Run(["audit", "phone", .. args], root, output, error);
        return (code, output.ToString(), error.ToString());
    }

    void Record(string client, bool delivery = true, bool answer = true, string path = "relay")
    {
        var audit = new AgentAuditLog(Profile);
        var session = Guid.NewGuid();
        var question = Guid.NewGuid();
        if (delivery)
        {
            Assert.True(audit.Append(new("out", question.ToString(), $"person:{client}", [], "push",
                session.ToString(), "delivered", "question")));
        }
        if (!answer) { return; }
        var gate = new GateAuditMetadata(1, Guid.NewGuid(), Guid.NewGuid(), 0, "intent", path, "person-client",
            session, "none", question);
        var entry = new AgentAuditEntry(path == "relay" ? "in" : "local", gate.Operation.ToString(),
            $"person:{client}", [], "session.answer", session.ToString(), "attempted", Gate: gate);
        Assert.True(audit.Append(entry));
        Assert.True(audit.Append(entry with { Outcome = "delivered", Gate = gate with { Phase = "terminal" } }));
    }

    [Fact]
    public void A_missing_delivery_fails_the_recorded_check_and_names_the_expected_client()
    {
        Record(Phone, delivery: false);
        var result = Run("--client", Phone, "--json");
        Assert.Equal(1, result.Code);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.Equal(Phone, doc.RootElement.GetProperty("missing")[0].GetString());
        var client = doc.RootElement.GetProperty("clients")[0];
        Assert.Equal(0, client.GetProperty("delivered").GetInt32());
        Assert.Equal(1, client.GetProperty("answered").GetInt32());
    }

    [Fact]
    public void Complete_evidence_reports_each_client_and_leaves_every_audit_byte_unchanged()
    {
        Record(Phone);
        Record(Other);
        var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);
        var result = Run("--client", Phone.ToUpperInvariant(), "--client", Other, "--json");
        Assert.Equal(0, result.Code);
        Assert.Empty(result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Equal(2, doc.RootElement.GetProperty("clients").GetArrayLength());
        foreach (var client in doc.RootElement.GetProperty("clients").EnumerateArray())
        {
            Assert.Equal(1, client.GetProperty("delivered").GetInt32());
            Assert.Equal(1, client.GetProperty("answeredAway").GetInt32());
        }
        Assert.Equal(files.Keys.Order(), Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order());
        foreach (var (file, bytes) in files) { Assert.Equal(bytes, File.ReadAllBytes(file)); }
        Assert.DoesNotContain("notices", result.Output);
    }

    [Theory]
    [InlineData(false, "relay", 0)]
    [InlineData(true, "local", 1)]
    public void Delivery_without_a_relay_answer_fails_and_prints_the_counts(bool answer, string path, int answered)
    {
        Record(Phone, answer: answer, path: path);
        var result = Run("--client", Phone);
        Assert.Equal(1, result.Code);
        Assert.Contains(Phone, result.Output);
        Assert.Contains($"delivered=1 answered={answered} answered-away=0", result.Output);
        Assert.Contains("missing: " + Phone, result.Output);
    }

    [Fact]
    public void A_corrupt_audit_never_passes_even_when_client_counts_are_complete()
    {
        Record(Phone);
        File.AppendAllText(Assert.Single(Directory.GetFiles(Path.Combine(Profile, "audit"), "agents-*.jsonl")), "corrupt\n");
        var result = Run("--client", Phone, "--json");
        Assert.Equal(1, result.Code);
        Assert.Contains("incomplete", result.Error);
        using var doc = JsonDocument.Parse(result.Output);
        Assert.False(doc.RootElement.GetProperty("complete").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public void A_missing_selected_profile_fails_without_creating_it()
    {
        var result = Run("--profile", "absent-profile", "--client", Phone);
        Assert.Equal(1, result.Code);
        Assert.Contains(Phone, result.Output);
        Assert.False(Directory.Exists(root));
    }

    [Theory]
    [InlineData()]
    [InlineData("--json")]
    [InlineData("--client")]
    [InlineData("--client", "unknown")]
    [InlineData("--client", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\n")]
    [InlineData("--client", Phone, "--profile", "..")]
    [InlineData("--client", Phone, "--profile", "--json")]
    [InlineData("--client", Phone, "--profile", "--client")]
    [InlineData("--client", Phone, "--profile", "-phone")]
    [InlineData("--client", Phone, "--profile", "default", "--profile", "other")]
    [InlineData("--client", Phone, "--unknown", "value")]
    [InlineData("--client", Phone, "--json", "--json")]
    public void Invalid_arguments_fail_visibly_before_reading_or_creating_a_profile(params string[] args)
    {
        var result = Run(args);
        Assert.Equal(2, result.Code);
        Assert.NotEmpty(result.Error);
        Assert.Empty(result.Output);
        Assert.False(Directory.Exists(root));
    }
}
