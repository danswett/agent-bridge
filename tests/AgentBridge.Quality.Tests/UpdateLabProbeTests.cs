using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AgentBridge.Quality;

public sealed class UpdateLabProbeTests : IDisposable
{
    readonly string scratch = Directory.CreateTempSubdirectory("update-lab-").FullName;
    public void Dispose() => Directory.Delete(scratch, true);

    static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    static byte[] Utf8(string json) => Encoding.UTF8.GetBytes(json);

    [Fact]
    public void The_pipe_is_named_as_the_product_names_it_from_the_user_and_the_profile_folder()
    {
        var folder = Path.Combine(scratch, "Profiles", "default");
        var name = UpdateLabProbe.PipeName("S-1-5-21-1-2-3-1001", folder);
        Assert.Matches(@"\AAgentBridge\.Host\.[0-9a-f]{16}\z", name);
        Assert.Equal(name, UpdateLabProbe.PipeName("S-1-5-21-1-2-3-1001", Path.Combine(scratch, "PROFILES", "x", "..", "Default")));
        Assert.NotEqual(name, UpdateLabProbe.PipeName("S-1-5-21-1-2-3-1002", folder));
        Assert.NotEqual(name, UpdateLabProbe.PipeName("S-1-5-21-1-2-3-1001", Path.Combine(scratch, "Profiles", "other")));
        // The product's own answer for this user and folder (LocalEndpoint.For), worked out by hand.
        if (OperatingSystem.IsWindows())
            Assert.Equal("AgentBridge.Host.662c4d3147e7fe48", UpdateLabProbe.PipeName("S-1-5-21-1-2-3-1001", @"C:\Data\AgentBridge\default"));
    }

    [Fact]
    public void A_frame_is_its_length_in_four_little_endian_bytes_then_the_message()
    {
        Assert.Equal(new byte[] { 3, 0, 0, 0, 1, 2, 3 }, UpdateLabProbe.Frame([1, 2, 3]));
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, UpdateLabProbe.Frame([]));
        Assert.Equal(new byte[] { 0x2C, 0x01, 0, 0 }, UpdateLabProbe.Frame(new byte[300])[..4]);
        Assert.Equal("""{"id":7,"op":"hello","data":{}}""", Encoding.UTF8.GetString(UpdateLabProbe.Hello(7)));
    }

    [Theory]
    [InlineData("""{"re":7,"ok":true,"result":{"protocol":1,"machine":{"hostVersion":"0.1.9"}}}""", true, "0.1.9")]
    [InlineData("""{"re":7,"ok":true}""", true, null)]
    [InlineData("""{"re":7,"ok":true,"result":{"machine":{"hostVersion":9}}}""", true, null)]
    [InlineData("""{"re":7,"ok":false,"error":"refused","result":{"machine":{"hostVersion":"0.1.9"}}}""", false, null)]
    [InlineData("""{"re":7}""", false, null)]
    [InlineData("""{"re":8,"ok":true,"result":{"machine":{"hostVersion":"0.1.9"}}}""", null, null)]
    [InlineData("""{"re":"7","ok":true}""", null, null)]
    [InlineData("""{"ev":"host.status","seq":1,"data":{}}""", null, null)]
    [InlineData("""[7]""", null, null)]
    [InlineData("""{"re":99999999999999999999,"ok":true}""", null, null)]
    [InlineData("""{"re":7.5,"ok":true}""", null, null)]
    public void Only_an_ok_answer_to_the_request_asked_counts_and_carries_the_hosts_version(string message, bool? answered, string? version)
    {
        Assert.Equal(answered, UpdateLabProbe.Answer(Utf8(message), 7, out var said));
        Assert.Equal(version, said);
    }

    [Fact]
    public void A_message_that_is_not_json_is_not_an_answer() =>
        Assert.ThrowsAny<JsonException>(() => UpdateLabProbe.Answer(Utf8("{"), 7, out _));

    [Fact]
    public void A_reading_names_the_host_by_its_place_in_the_installation_and_reads_back_as_written()
    {
        var root = Path.Combine(scratch, "AgentBridgeApp") + Path.DirectorySeparatorChar;
        Assert.Equal("current/agent-bridge-host.exe", UpdateLabProbe.Relative(root, Path.Combine(root, "current", "agent-bridge-host.exe")));
        UpdateLabSample[] written = [new(0, Start, true, true, true, "current/agent-bridge-host.exe", "0.1.9"), new(100, Start.AddMilliseconds(100), false, false, true)];
        var lines = written.Select(UpdateLabProbe.Line).ToArray();
        Assert.Equal("""{"t":100,"utc":"2026-12-18T09:00:00.1+00:00","hostProcess":false,"hostPipe":false,"window":true}""", lines[1]);
        Assert.DoesNotContain(scratch, lines[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(written, UpdateLabProbe.ReadSamples(lines));
    }

    // A keeper, a session's console and a CLI client run the same image from the installation; only the process
    // that answers the profile's pipe is its serving host, so it alone names HostImage.
    [Fact]
    public void The_host_is_the_process_serving_the_pipe_never_a_keeper_or_client_of_the_same_image()
    {
        var root = Path.Combine(scratch, "AgentBridgeApp") + Path.DirectorySeparatorChar;
        (int, string)[] running = [(10, Path.Combine(root, "app-0.1.1", "agent-bridge-host.exe")), (20, Path.Combine(root, "current", "agent-bridge-host.exe"))];
        Assert.Equal(Path.Combine(root, "current", "agent-bridge-host.exe"), UpdateLabProbe.ServingHost(20, running));
        Assert.Null(UpdateLabProbe.ServingHost(null, running));
        Assert.Null(UpdateLabProbe.ServingHost(30, running));
    }

    [Fact]
    public void A_torn_last_line_is_dropped_and_any_other_line_that_is_not_a_reading_is_refused()
    {
        var good = UpdateLabProbe.Line(new(0, Start, true, true, true));
        Assert.Equal(2, UpdateLabProbe.ReadSamples([good, "", good, good[..20]]).Count);
        Assert.Empty(UpdateLabProbe.ReadSamples([]));
        Assert.Equal("line 2 of the probe's readings is not a reading", Assert.Throws<InvalidDataException>(() => UpdateLabProbe.ReadSamples([good, "{", good])).Message);
        Assert.Equal("line 1 of the probe's readings is not a reading", Assert.Throws<InvalidDataException>(() => UpdateLabProbe.ReadSamples(["""{"t":1}""", good])).Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void A_probe_restarted_after_a_torn_write_drops_the_torn_line_before_it_appends(int whole)
    {
        var file = Path.Combine(scratch, "readings.jsonl");
        var good = UpdateLabProbe.Line(new(0, Start, true, true, true));
        File.WriteAllText(file, string.Concat(Enumerable.Repeat(good + "\n", whole)) + good[..20]);
        using (var writer = new StreamWriter(UpdateLabProbe.OpenReadings(file)))
            writer.WriteLine(good);
        Assert.Equal(whole + 1, UpdateLabProbe.ReadSamples(File.ReadAllLines(file)).Count);

        using (var writer = new StreamWriter(UpdateLabProbe.OpenReadings(file)))
            writer.WriteLine(good);
        Assert.Equal(whole + 2, UpdateLabProbe.ReadSamples(File.ReadAllLines(file)).Count);
    }

    [Theory]
    [InlineData("update-lab-probe needs --profile-folder.", "--root", "r")]
    [InlineData("Unexpected argument '--other'.", "--other", "x")]
    [InlineData("Unexpected argument 'root'.", "root", "r")]
    [InlineData("--root needs a value.", "--root")]
    [InlineData("--root needs a value.", "--root", "--out")]
    [InlineData("--interval-ms must be a whole number above zero.", "--root", "r", "--profile-folder", "p", "--out", "o", "--stop", "", "--interval-ms", "0")]
    [InlineData("--max-minutes must be a whole number above zero.", "--root", "r", "--profile-folder", "p", "--out", "o", "--stop", "", "--max-minutes", "-5")]
    public void Arguments_are_refused_before_anything_is_read_or_written(string expected, params string[] args)
    {
        // Were a bad value ever let through, the probe would find its stop file there and end at once, writing in the scratch folder.
        File.WriteAllText(Path.Combine(scratch, "stop"), "");
        args = [.. args.Select(a => a is "r" or "p" or "o" ? Path.Combine(scratch, a) : a.Length == 0 ? Path.Combine(scratch, "stop") : a)];
        using var output = new StringWriter();
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() => Program.Run(["update-lab-probe", .. args], output)).Message);
        Assert.Equal(180, UpdateLabProbe.Number(new() { ["max-minutes"] = "180" }, "max-minutes", 1));
        Assert.Equal(7, UpdateLabProbe.Number([], "max-minutes", 7));
    }

    // A stand-in host on the profile's pipe name, claimed as a host claims it (the first instance
    // of the name, or nothing): it answers hello, ok or not, until it is ended.
    static async Task ServeAsync(string pipe, CancellationToken until, bool ok = true, Action? answered = null)
    {
        await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
        await server.WaitForConnectionAsync(until);
        var header = new byte[4];
        while (true)
        {
            await server.ReadExactlyAsync(header, until);
            var body = new byte[BitConverter.ToInt32(header)];
            await server.ReadExactlyAsync(body, until);
            using var request = JsonDocument.Parse(body);
            Assert.Equal("hello", request.RootElement.GetProperty("op").GetString());
            await server.WriteAsync(UpdateLabProbe.Frame(Utf8("""{"ev":"host.status","seq":1,"data":{}}""")), until);
            await server.WriteAsync(UpdateLabProbe.Frame(Utf8("{\"re\":" + request.RootElement.GetProperty("id").GetInt64() + ",\"ok\":" + (ok ? "true" : "false") + ",\"result\":{\"machine\":{\"hostVersion\":\"9.9.9\"}}}")), until);
            answered?.Invoke();
        }
    }

    Task<int> Probe(string pipeFolder, string readings, string stop, int intervalMs) => Task.Run(() => Program.Run(["update-lab-probe", "--root", scratch,
        "--profile-folder", pipeFolder, "--out", readings, "--stop", stop, "--interval-ms", $"{intervalMs}", "--max-minutes", "1"], TextWriter.Null));

    static async Task<IReadOnlyList<UpdateLabSample>> SeenAsync(string readings)
    {
        for (var tries = 0; ; tries++, await Task.Delay(20))
        {
            try
            {
                using var file = new FileStream(readings, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return UpdateLabProbe.ReadSamples(new StreamReader(file).ReadToEnd().Split('\n'));
            }
            catch (FileNotFoundException) when (tries < 500) { }
        }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task The_probe_sees_a_host_answer_go_away_and_come_back_and_stops_when_told()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (profile, readings, stop) = (Path.Combine(scratch, "default"), Path.Combine(scratch, "samples.jsonl"), Path.Combine(scratch, "stop"));
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var pipe = UpdateLabProbe.PipeName(identity.User!.Value, profile);
        var probe = Probe(profile, readings, stop, 100);
        async Task<int> UntilAsync(bool answering, int after)
        {
            for (var tries = 0; tries < 300; tries++, await Task.Delay(50))
                if (await SeenAsync(readings) is var seen && seen.Skip(after).Any(s => s.HostPipe == answering)) return seen.Count;
            throw new TimeoutException($"no reading with the pipe {(answering ? "answering" : "silent")}");
        }
        var silent = await UntilAsync(false, 0);
        foreach (var round in new[] { 1, 2 })
        {
            using var ended = new CancellationTokenSource();
            var host = ServeAsync(pipe, ended.Token);
            var answered = await UntilAsync(true, silent);
            await ended.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host);
            silent = await UntilAsync(false, answered);
        }
        // A host that answers, but not ok, is not serving: no reading while it is up says so.
        using (var ended = new CancellationTokenSource())
        {
            var refused = new TaskCompletionSource();
            var host = ServeAsync(pipe, ended.Token, ok: false, () => refused.TrySetResult());
            await refused.Task.WaitAsync(TimeSpan.FromSeconds(20));
            // The probe hangs up on a refusal, which ends this stand-in with the pipe's close (not the guard's
            // timeout); a few readings pass before it is checked.
            await Assert.ThrowsAnyAsync<IOException>(() => host.WaitAsync(TimeSpan.FromSeconds(20)));
            await Task.Delay(300);
        }
        File.WriteAllText(stop, "");
        Assert.Equal(0, await probe.WaitAsync(TimeSpan.FromSeconds(20)));
        var all = UpdateLabProbe.ReadSamples(File.ReadLines(readings));
        Assert.All(all, s => Assert.Equal((false, false, s.HostPipe ? "9.9.9" : null, null), (s.HostProcess, s.Window, s.HostVersion, s.HostImage)));
        Assert.Equal(2, UpdateLabIntervals.Gaps(all, "pipe", s => !s.HostPipe).Count);
        Assert.InRange(UpdateLabIntervals.LongestSpacingMs(all), 1, UpdateLabVerdict.StallMs);
    }

    // The probe must never be why an update fails. Between two readings five seconds apart it still
    // holds its end of a pipe whose host has gone, and the next host claims the name as its first
    // instance (LocalServer): Windows lets it, at once, and this fails if that ever stops being so.
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_probes_end_of_a_pipe_whose_host_has_gone_does_not_keep_the_next_host_from_claiming_the_name()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (profile, readings, stop) = (Path.Combine(scratch, "release"), Path.Combine(scratch, "samples.jsonl"), Path.Combine(scratch, "stop"));
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var pipe = UpdateLabProbe.PipeName(identity.User!.Value, profile);
        using var ended = new CancellationTokenSource();
        var answers = new TaskCompletionSource();
        var host = ServeAsync(pipe, ended.Token, answered: () => answers.TrySetResult());
        var probe = Probe(profile, readings, stop, 5000);
        await answers.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await ended.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host);
        var claimed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { await using var next = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance); break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Assert.InRange(claimed.ElapsedMilliseconds, 0, 2000); await Task.Delay(20); }
        }
        File.WriteAllText(stop, "");
        Assert.Equal(0, await probe.WaitAsync(TimeSpan.FromSeconds(20)));
    }
}