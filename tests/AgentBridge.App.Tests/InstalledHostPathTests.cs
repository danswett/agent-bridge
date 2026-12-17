using AgentBridge.App.Core;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class InstalledHostPathTests
{
    const string Current = @"C:\Apps\AgentBridgeApp\current";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"C:\Tools;%SDK_HOME%\bin")]
    public void Installing_adds_the_stable_host_directory_without_changing_other_entries(string? before)
    {
        var storage = new FakePath { Value = before };
        storage.Registration.Set(true);

        Assert.Equal(string.IsNullOrEmpty(before) ? Current : before + ";" + Current, storage.Value);
        Assert.Equal(1, storage.Writes);
    }

    [Fact]
    public void Reinstalling_and_updating_leave_one_stable_entry_and_do_not_rewrite_it()
    {
        var storage = new FakePath { Value = @"C:\Tools" };
        storage.Registration.Set(true);
        storage.Registration.Set(true);
        storage.Registration.Set(true);

        Assert.Equal(@"C:\Tools;" + Current, storage.Value);
        Assert.Equal(1, storage.Writes);
        Assert.DoesNotContain("app-", storage.Value);
    }

    [Fact]
    public void Installing_collapses_equivalent_entries_but_preserves_unrelated_paths_verbatim()
    {
        var storage = new FakePath
        {
            Value = "C:\\Tools;; \"c:\\apps\\agentbridgeapp\\current\\\" ;%SDK_HOME%\\bin;" + Current
        };
        storage.Registration.Set(true);

        Assert.Equal(@"C:\Tools;;%SDK_HOME%\bin;" + Current, storage.Value);
    }

    [Fact]
    public void An_existing_equivalent_entry_needs_no_write()
    {
        var before = @"C:\Tools;""c:/apps/agentbridgeapp/current/""";
        var storage = new FakePath { Value = before };
        storage.Registration.Set(true);

        Assert.Equal(before, storage.Value);
        Assert.Equal(0, storage.Writes);
    }

    [Fact]
    public void Uninstalling_removes_only_this_installations_entries()
    {
        var storage = new FakePath
        {
            Value = Current + @";C:\Other\AgentBridgeApp\current;%SDK_HOME%\bin;" + Current.ToLowerInvariant() + "\\"
        };
        storage.Registration.Set(false);
        storage.Registration.Set(false);

        Assert.Equal(@"C:\Other\AgentBridgeApp\current;%SDK_HOME%\bin", storage.Value);
        Assert.Equal(1, storage.Writes);
    }

    [Fact]
    public void Uninstalling_the_only_entry_removes_the_user_PATH_value()
    {
        var storage = new FakePath { Value = Current };
        storage.Registration.Set(false);

        Assert.Null(storage.Value);
        Assert.Equal(1, storage.Writes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"C:\Tools")]
    public void Uninstalling_without_an_owned_entry_writes_nothing(string? before)
    {
        var storage = new FakePath { Value = before };
        storage.Registration.Set(false);

        Assert.Equal(before, storage.Value);
        Assert.Equal(0, storage.Writes);
    }

    [Fact]
    public void A_failed_PATH_write_is_not_reported_as_success()
    {
        var storage = new FakePath { WriteFailure = new UnauthorizedAccessException("fake refusal") };

        Assert.Throws<UnauthorizedAccessException>(() => storage.Registration.Set(true));
        Assert.Equal(0, storage.Notifications);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Portable_copies_never_read_or_change_the_user_PATH(bool installed)
    {
        var storage = new FakePath { Value = Current };
        new InstalledHostPath(Current, storage, portable: true).Set(installed);

        Assert.Equal(0, storage.Reads);
        Assert.Equal(0, storage.Writes);
        Assert.Equal(0, storage.Notifications);
    }

    [Theory]
    [InlineData(UserPathKind.Plain)]
    [InlineData(UserPathKind.Expandable)]
    public void Registration_preserves_the_registry_kind_and_notifies_after_saving(UserPathKind kind)
    {
        var storage = new FakePath { Value = @"%SDK_HOME%\bin", Kind = kind };
        storage.Registration.Set(true);

        Assert.Equal(kind, storage.Kind);
        Assert.Equal(["read", "write", "notify"], storage.Events);
    }

    [Fact]
    public void A_notification_failure_can_be_retried_without_rewriting_PATH()
    {
        var storage = new FakePath { NotifyFailure = new IOException("fake broadcast failure") };
        Assert.Throws<IOException>(() => storage.Registration.Set(true));
        Assert.Equal(Current, storage.Value);
        storage.NotifyFailure = null;
        storage.Registration.Set(true);

        Assert.Equal(1, storage.Writes);
        Assert.Equal(2, storage.Notifications);
    }

    [Fact]
    public void A_non_string_registry_value_is_preserved_and_reported()
    {
        var storage = new FakePath { Kind = UserPathKind.Unsupported };

        Assert.Throws<InvalidOperationException>(() => storage.Registration.Set(true));
        Assert.Equal(0, storage.Writes);
        Assert.Equal(0, storage.Notifications);
    }

    // #6842: after slot migration the entry follows the root alias, in place, once; other entries untouched.
    [Fact]
    public void After_slot_migration_the_entry_moves_to_the_root_once_and_keeps_the_others()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "abpath-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var current = Path.Combine(root, "current");
            var storage = new FakePath { Value = $@"C:\Tools;{current};%SDK_HOME%\bin" };
            InstalledHostPath.ForRoot(root, storage, installed: true, portable: false);
            Assert.Equal(0, storage.Writes);

            File.WriteAllText(Path.Combine(root, "agent-bridge-hostw.exe"), "");
            File.WriteAllText(Path.Combine(root, "agent-bridge-host.exe"), "");
            InstalledHostPath.ForRoot(root, storage, installed: true, portable: false);
            InstalledHostPath.ForRoot(root, storage, installed: true, portable: false);
            Assert.Equal($@"C:\Tools;{root};%SDK_HOME%\bin", storage.Value);
            Assert.Equal(1, storage.Writes);

            storage.Value += ";" + current;
            InstalledHostPath.ForRoot(root, storage, installed: false, portable: false);
            Assert.Equal(@"C:\Tools;%SDK_HOME%\bin", storage.Value);
        }
        finally { Directory.Delete(root, true); }
    }

    // The entry never moves to a root that lacks a command current served: agent-bridge-host keeps working.
    [Fact]
    public void A_root_without_agent_bridge_host_keeps_the_entry_on_current_and_says_so()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "abpath-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "agent-bridge-hostw.exe"), "");
            var before = $@"C:\Tools;{Path.Combine(root, "current")}";
            var storage = new FakePath { Value = before };
            var log = new List<string>();
            InstalledHostPath.ForRoot(root, storage, installed: true, portable: false, log.Add);

            Assert.Equal(before, storage.Value);
            Assert.Equal(0, storage.Writes);
            Assert.Contains("agent-bridge-host.exe", Assert.Single(log));
        }
        finally { Directory.Delete(root, true); }
    }

    sealed class FakePath : IUserPath
    {
        public string? Value;
        public UserPathKind Kind = UserPathKind.Expandable;
        public int Reads;
        public int Writes;
        public int Notifications;
        public Exception? WriteFailure;
        public Exception? NotifyFailure;
        public List<string> Events = [];
        public InstalledHostPath Registration => new(Current, this);
        public (string?, UserPathKind) Read()
        {
            Reads++;
            Events.Add("read");
            return (Value, Kind);
        }
        public void Write(string? value, UserPathKind kind)
        {
            if (WriteFailure is { } failure) { throw failure; }
            Value = value;
            Kind = kind;
            Writes++;
            Events.Add("write");
        }
        public void Notify()
        {
            Notifications++;
            Events.Add("notify");
            if (NotifyFailure is { } failure) { throw failure; }
        }
    }
}
