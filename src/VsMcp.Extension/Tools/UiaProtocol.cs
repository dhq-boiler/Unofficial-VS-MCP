using System;
using System.Globalization;
using System.Text;
using System.IO;
using System.Threading.Tasks;

namespace VsMcp.Uia;

internal sealed class UiaRequest
{
    // Redirected console encodings can differ between the VS and worker processes.
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    internal readonly string Selector;
    internal readonly bool ByName;
    internal readonly string Value;
    internal readonly long Deadline;

    internal UiaRequest(string selector, bool byName, string value, long deadline)
    {
        if (string.IsNullOrEmpty(selector) || selector.IndexOf('\0') >= 0 || value?.IndexOf('\0') >= 0)
            throw new ArgumentException("Invalid UIA input.");
        Selector = selector;
        ByName = byName;
        Value = value;
        Deadline = deadline;
    }

    internal string Encode() => string.Join(":", Deadline.ToString(CultureInfo.InvariantCulture),
        ByName ? "name" : "id", Convert.ToBase64String(Utf8.GetBytes(Selector)),
        Value == null ? "-" : Convert.ToBase64String(Utf8.GetBytes(Value)));

    internal static UiaRequest Decode(string line)
    {
        var fields = line.Split(':');
        if (fields.Length != 4 || (fields[1] != "name" && fields[1] != "id"))
            throw new FormatException();
        return new UiaRequest(Utf8.GetString(Convert.FromBase64String(fields[2])), fields[1] == "name",
            fields[3] == "-" ? null : Utf8.GetString(Convert.FromBase64String(fields[3])),
            long.Parse(fields[0], CultureInfo.InvariantCulture));
    }

    internal async Task<string> ExchangeAsync(TextWriter output, TextReader input, Action check)
    {
        check();
        await output.WriteLineAsync(Encode()).ConfigureAwait(false);
        var reply = await input.ReadLineAsync().ConfigureAwait(false);
        switch (reply)
        {
            case "unsupported":
            case "protected":
            case "ambiguous":
            case "readonly":
                return reply;
            case "ready":
                check();
                await output.WriteLineAsync("commit").ConfigureAwait(false);
                if (await input.ReadLineAsync().ConfigureAwait(false) == "done") return "done";
                break;
        }
        // A lost acknowledgement may follow a successful action. Never resend it.
        throw new IOException("Unconfirmed UIA operation.");
    }
}
