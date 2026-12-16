using System.Security.Cryptography;
using System.Text;

namespace AgentBridge.Host;

internal static class SecretInput
{
    public static string? Read(TextWriter echo, Func<ConsoleKeyInfo>? readKey = null)
    {
        if (readKey is null && Console.IsInputRedirected)
        {
            var value = Console.In.ReadLine();
            echo.WriteLine(new string('*', value?.Length ?? 0));
            return value;
        }
        var text = new StringBuilder();
        while (true)
        {
            var key = readKey?.Invoke() ?? Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { break; }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0) { text.Length--; echo.Write("\b \b"); }
            }
            else if (!char.IsControl(key.KeyChar) || char.IsWhiteSpace(key.KeyChar))
            {
                text.Append(key.KeyChar);
                echo.Write('*');
            }
        }
        echo.WriteLine();
        return text.ToString();
    }

    public static void Received(string value, TextWriter output, bool fingerprint = false)
    {
        output.Write($"Received {value.Length} characters (masked); whitespace: {(value.Any(char.IsWhiteSpace) ? "yes" : "no")}");
        if (fingerprint) { output.Write("; sha256: " + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8]); }
        output.WriteLine(".");
    }

}
