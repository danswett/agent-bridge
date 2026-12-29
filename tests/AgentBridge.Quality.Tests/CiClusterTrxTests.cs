using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;

namespace AgentBridge.Quality.Tests;

public sealed class CiClusterTrxTests
{
    internal const string Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    internal static byte[] ZipOf(Action<ZipArchive> fill)
    {
        var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true)) fill(archive);
        return bytes.ToArray();
    }

    internal static void Write(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(text);
    }

    /// <summary>A zip of one sanitized TRX holding these results.</summary>
    internal static byte[] Zip(params (string Test, string Outcome)[] results) => ZipOf(archive => Write(archive, "trx/a.trx",
        $"<TestRun xmlns=\"{Ns}\"><Results>" + string.Concat(results.Select(r =>
            $"<UnitTestResult testName=\"{SecurityElement.Escape(r.Test).Replace("\n", "&#10;", StringComparison.Ordinal)}\" outcome=\"{r.Outcome}\" />"))
        + "</Results></TestRun>"));

    /// <summary>A zip of .trx entries, each <paramref name="megabytes"/> of whitespace inside a TestRun once inflated.</summary>
    internal static byte[] Inflating(int entries, int megabytes) => ZipOf(archive =>
    {
        var space = Encoding.ASCII.GetBytes(new string(' ', 1 << 20));
        for (var i = 0; i < entries; i++)
        {
            using var stream = archive.CreateEntry($"trx/{i}.trx", CompressionLevel.Fastest).Open();
            stream.Write(Encoding.ASCII.GetBytes($"<TestRun xmlns=\"{Ns}\">"));
            for (var m = 0; m < megabytes; m++) stream.Write(space);
            stream.Write("</TestRun>"u8);
        }
    });

    [Fact]
    public void Trx_is_streamed_as_namespaced_xml_with_the_worst_outcome_kept_and_not_executed_ignored()
    {
        var zip = ZipOf(archive =>
        {
            Write(archive, "x/run.TRX", $"""
                <TestRun xmlns="{Ns}"><Results>
                <!-- <UnitTestResult testName="In.Comment" outcome="Failed" -->
                <UnitTestResult testName="Retried" outcome="Failed" /><UnitTestResult outcome="Passed" testName="Retried" />
                <UnitTestResult testName="Slow" outcome="Passed" /><UnitTestResult testName="Slow" outcome="Timeout" />
                <UnitTestResult testName="Fine" outcome="Passed" /><UnitTestResult testName="Skipped" outcome="NotExecuted" />
                <Other xmlns=""><UnitTestResult testName="No.Namespace" outcome="Failed" /></Other></Results></TestRun>
                """);
            Write(archive, "notes.txt", "<UnitTestResult testName=\"Text\" outcome=\"Failed\"");
        });
        Assert.Equal(new Dictionary<string, string> { ["Retried"] = "Failed", ["Slow"] = "Timeout", ["Fine"] = "Passed" }, CiClusterTrx.Outcomes(zip));
    }

    [Fact]
    public void The_withheld_check_is_charged_to_the_shared_inflate_budget()
    {
        // Four 1 MiB entries, no marker: with the budget nearly spent, looking for a marker must still be refused.
        var inflated = new StrongBox<long>(CiClusterTrx.MaxTotalBytes - (2L << 20));
        Assert.Throws<InvalidDataException>(() => CiClusterTrx.Outcomes(Inflating(4, 1), inflated, withheld: true));
        Assert.True(inflated.Value > CiClusterTrx.MaxTotalBytes - (2L << 20));
    }

    [Fact]
    public void A_dtd_is_refused()
    {
        var zip = ZipOf(archive => Write(archive, "a.trx", $"<!DOCTYPE TestRun [<!ENTITY x \"y\">]><TestRun xmlns=\"{Ns}\" />"));
        Assert.Throws<System.Xml.XmlException>(() => CiClusterTrx.Outcomes(zip));
    }

    [Theory]
    [InlineData("listed")]
    [InlineData("download")]
    [InlineData("entries")]
    [InlineData("entry")]
    [InlineData("total")]
    public void Oversized_artifacts_are_refused(string limit)
    {
        var downloaded = false;
        var zip = limit switch
        {
            "download" => new byte[CiClusterTrx.MaxArtifactBytes + 1],
            "entries" => ZipOf(a => { for (var i = 0; i <= CiClusterTrx.MaxEntries; i++) Write(a, $"{i}.txt", ""); }),
            "entry" => Inflating(1, (int)(CiClusterTrx.MaxEntryBytes >> 20) + 1),
            "total" => Inflating(3, 40),
            _ => Zip(("T.X", "Failed")),
        };
        Assert.Throws<InvalidDataException>(() => CiClusterTrx.Read(limit == "listed" ? CiClusterTrx.MaxArtifactBytes + 1 : 1000,
            () => { downloaded = true; return zip; }, new StrongBox<long>()));
        Assert.Equal(limit != "listed", downloaded);
    }

    [Fact]
    public void The_inflated_byte_cap_is_shared_across_artifacts()
    {
        var inflated = new StrongBox<long>();
        Assert.Empty(CiClusterTrx.Read(1000, () => Inflating(1, 45), inflated));
        Assert.Empty(CiClusterTrx.Read(1000, () => Inflating(1, 45), inflated));
        Assert.Throws<InvalidDataException>(() => CiClusterTrx.Read(1000, () => Inflating(1, 45), inflated));
    }

    [Fact]
    public void Untrusted_text_cannot_start_a_workflow_command_break_a_table_or_mention_anyone()
    {
        const string evil = "Evil|`x`<b>@team\\\n::error::pwn [a](b) ##[error]x ##VSO[task.setvariable]y";
        Assert.Equal("Evil|`x`<b>@team\\ : :error: :pwn [a](b) # #[error]x # #VSO[task.setvariable]y", CiClusterTrx.Plain(evil));
        Assert.Equal("Evil&#124;&#96;x&#96;&lt;b&gt;&#64;team&#92; : :error: :pwn &#91;a&#93;(b) # #&#91;error&#93;x # #VSO&#91;task.setvariable&#93;y",
            CiClusterTrx.Cell(evil));
        Assert.Equal(303, CiClusterTrx.Plain(new string('a', 400)).Length);
    }
}
