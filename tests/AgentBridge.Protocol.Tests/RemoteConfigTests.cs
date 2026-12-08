using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;
using Xunit;

public sealed class RemoteConfigTests
{
    const string Revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string ChangeId = "98765432-1234-4234-8234-123456789abc";
    static string ChangeArgs => $$"""{"key":"agentMessaging.laneDelivery","revision":"{{Revision}}","operation":"set","value":true}""";
    static string UndoArgs => $$"""{"change":"{{ChangeId}}","revision":"{{Revision}}"}""";

    [Theory]
    [InlineData("set", true)]
    [InlineData("set", false)]
    [InlineData("unset", null)]
    public void Changes_distinguish_explicit_booleans_from_removing_the_setting(string operation, bool? value)
    {
        var args = JsonNode.Parse(ChangeArgs)!.AsObject();
        args["operation"] = operation;
        if (value is null) { args.Remove("value"); } else { args["value"] = value.Value; }
        var result = RemoteConfigProtocol.ReadChange(Body(RemoteConfigProtocol.Change, args.ToJsonString()));
        Assert.Null(result.Problem);
        Assert.Equal(new RemoteConfigChange(RemoteConfigProtocol.LaneDelivery, Revision, value), result.Change);
    }

    [Theory]
    [InlineData("permissions.remoteManage")]
    [InlineData("agentMessaging.remote")]
    [InlineData("agentMessaging.liteKill")]
    [InlineData("launch.remoteFolderTrust")]
    [InlineData("agentMessaging")]
    [InlineData("agentMessaging.laneDelivery.extra")]
    [InlineData("AgentMessaging.laneDelivery")]
    [InlineData("agentMessaging.*")]
    [InlineData("")]
    public void Only_the_exact_lane_delivery_key_is_a_delegable_change(string key)
    {
        var args = JsonNode.Parse(ChangeArgs)!;
        args["key"] = key;
        var result = RemoteConfigProtocol.ReadChange(Body(RemoteConfigProtocol.Change, args.ToJsonString()));
        Assert.Null(result.Change);
        Assert.Equal("key-not-allowed", result.Problem);
    }

    [Theory]
    [InlineData("value", "null")]
    [InlineData("value", "\"true\"")]
    [InlineData("value", "1")]
    [InlineData("value", "{}")]
    [InlineData("operation", "\"toggle\"")]
    [InlineData("operation", "\"SET\"")]
    [InlineData("operation", "\"unset\"")]
    [InlineData("revision", "null")]
    [InlineData("revision", "\"\"")]
    [InlineData("revision", "\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"")]
    [InlineData("revision", "\"gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg\"")]
    public void Invalid_values_operations_and_revision_preconditions_refuse(string field, string json)
    {
        var args = JsonNode.Parse(ChangeArgs)!;
        args[field] = JsonNode.Parse(json);
        AssertBadChange(args.ToJsonString());
    }

    [Theory]
    [InlineData("key")]
    [InlineData("revision")]
    [InlineData("operation")]
    [InlineData("value")]
    public void Set_requires_every_precondition_and_a_boolean(string field)
    {
        var args = JsonNode.Parse(ChangeArgs)!.AsObject();
        args.Remove(field);
        Assert.NotNull(RemoteConfigProtocol.ReadChange(Body(RemoteConfigProtocol.Change, args.ToJsonString())).Problem);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("toggle")]
    [InlineData("UNSET")]
    public void Removing_the_value_is_not_an_implicit_unset(string? operation)
    {
        var args = JsonNode.Parse(ChangeArgs)!.AsObject();
        args.Remove("value");
        args["operation"] = operation;
        AssertBadChange(args.ToJsonString());
    }

    [Theory]
    [InlineData("\"key\":\"agentMessaging.laneDelivery\"")]
    [InlineData("\"revision\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"")]
    [InlineData("\"operation\":\"set\"")]
    [InlineData("\"value\":false")]
    [InlineData("\"grant\":\"pretend-authority\"")]
    [InlineData("\"Key\":\"agentMessaging.laneDelivery\"")]
    public void Duplicate_unknown_and_wrong_case_fields_do_not_become_a_change(string field) =>
        AssertBadChange(ChangeArgs[..^1] + "," + field + "}");

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("true")]
    public void Non_object_arguments_refuse(string args) => AssertBadChange(args);

    [Theory]
    [InlineData("action")]
    [InlineData("session")]
    [InlineData("question")]
    [InlineData("shown")]
    [InlineData("hash")]
    public void A_command_for_another_action_target_or_external_payload_cannot_change_or_undo_config(string field)
    {
        foreach (var undo in new[] { false, true })
        {
            var body = Body(undo ? RemoteConfigProtocol.Undo : RemoteConfigProtocol.Change, undo ? UndoArgs : ChangeArgs);
            body = field switch
            {
                "action" => body with { Action = "manage.restart" },
                "session" => body with { Target = body.Target with { Session = ChangeId } },
                "question" => body with { Target = body.Target with { Question = "question" } },
                "shown" => body with { Target = body.Target with { Shown = Revision } },
                _ => body with { ContentSha256 = Revision },
            };
            Assert.Equal(ManageReason.BadArgs, undo
                ? RemoteConfigProtocol.ReadUndo(body).Problem : RemoteConfigProtocol.ReadChange(body).Problem);
        }
    }

    [Fact]
    public void Undo_names_one_exact_change_and_the_current_revision()
    {
        var result = RemoteConfigProtocol.ReadUndo(Body(RemoteConfigProtocol.Undo, UndoArgs));
        Assert.Null(result.Problem);
        Assert.Equal(new RemoteConfigUndo(Guid.Parse(ChangeId), Revision), result.Undo);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("""{"change":"00000000-0000-0000-0000-000000000000","revision":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")]
    [InlineData("""{"change":"98765432123442348234123456789abc","revision":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")]
    [InlineData("""{"change":"98765432-1234-4234-8234-123456789ABC","revision":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")]
    [InlineData("""{"change":"98765432-1234-4234-8234-123456789abc","revision":"bad"}""")]
    public void Undo_refuses_missing_or_ambiguous_identity_and_revision(string args)
    {
        var result = RemoteConfigProtocol.ReadUndo(Body(RemoteConfigProtocol.Undo, args));
        Assert.Null(result.Undo);
        Assert.Equal(ManageReason.BadArgs, result.Problem);
    }

    [Theory]
    [InlineData("\"change\":\"98765432-1234-4234-8234-123456789abc\"")]
    [InlineData("\"revision\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"")]
    [InlineData("\"value\":true")]
    public void Undo_also_rejects_duplicate_and_unknown_fields(string field) =>
        Assert.Equal(ManageReason.BadArgs, RemoteConfigProtocol.ReadUndo(
            Body(RemoteConfigProtocol.Undo, UndoArgs[..^1] + "," + field + "}")).Problem);

    static void AssertBadChange(string args)
    {
        var result = RemoteConfigProtocol.ReadChange(Body(RemoteConfigProtocol.Change, args));
        Assert.Null(result.Change);
        Assert.Equal(ManageReason.BadArgs, result.Problem);
    }

    static CommandBody Body(string action, string args) => new()
    {
        V = 1, Action = action, Request = ChangeId,
        Principal = new() { Kind = "user", Device = new('1', 32) },
        Target = new() { Machine = new('2', 32) }, To = new('2', 32),
        IssuedAt = 1, ExpiresAt = 121, Args = JsonDocument.Parse(args).RootElement.Clone(),
    };
}
