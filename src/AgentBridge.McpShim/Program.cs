using System.Text;
using AgentBridge.McpShim;

// agent-bridge-mcp --pointer <host pointer file> --install <installation root>: the agent's MCP entry (#7455, docs/protocol/local-pipe.md).
// Only protocol lines go to stdout; the shim's own reasons go to stderr.
string? pointer = null, install = null;
for (var i = 0; i + 1 < args.Length; i += 2)
{
    switch (args[i])
    {
        case "--pointer" when pointer is null: pointer = args[i + 1]; break;
        case "--install" when install is null: install = args[i + 1]; break;
        default: pointer = install = null; i = args.Length; break;
    }
}
if (args.Length != 4 || pointer is null || install is null || !Path.IsPathFullyQualified(pointer) || !Path.IsPathFullyQualified(install))
{
    Console.Error.WriteLine("usage: agent-bridge-mcp --pointer <file> --install <folder>");
    return 2;
}

var utf8 = new UTF8Encoding(false);
using var input = new StreamReader(Console.OpenStandardInput(), utf8);
using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { NewLine = "\n" };
await new Relay(_ => Task.FromResult(ProcessChild.Start(pointer, install)), output, Console.Error).RunAsync(input);
return 0;
