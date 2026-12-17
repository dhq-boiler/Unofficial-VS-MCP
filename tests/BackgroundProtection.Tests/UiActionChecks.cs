using System;
using System.IO;
using VsMcp.Uia;

namespace VsMcp.Extension.Tools;

internal static class UiTools
{
    internal static void CheckActions(Action<string, Action> test, Action<bool, string> require)
    {
        var click = new UiaRequest("Button:実行", true, null, 123);
        test("Invoke and empty replacement are different commands", () =>
        {
            var copy = UiaRequest.Decode(click.Encode());
            require(copy.ByName && copy.Selector == click.Selector && copy.Value == null && copy.Deadline == 123, "Invoke changed.");
            var clear = UiaRequest.Decode(new UiaRequest("input", false, "", 34).Encode());
            require(!clear.ByName && clear.Value == "", "Empty replacement lost.");
        });
        test("Unicode, newlines and protocol words stay inside a single request", () =>
        {
            var text = "日本語🌸:\r\ncommit\nready";
            var wire = new UiaRequest("id", false, text, 12).Encode();
            require(!wire.Contains("\n") && UiaRequest.Decode(wire).Value == text, "Corrupt value.");
        });
        test("Invalid selectors and truncated values cannot initiate actions", () =>
        {
            foreach (var id in new[] { "", "x\0y" })
            {
                try { new UiaRequest(id, false, null, 0); }
                catch (ArgumentException) { continue; }
                throw new Exception("Invalid selector accepted.");
            }
            try { new UiaRequest("id", false, "a\0b", 0); }
            catch (ArgumentException) { return; }
            throw new Exception("NUL value accepted.");
        });
        test("Provider refusals do not authorize an operation", () =>
        {
            foreach (var refusal in new[] { "ambiguous", "protected", "readonly", "unsupported" })
            {
                var output = new StringWriter();
                var result = click.ExchangeAsync(output, new StringReader(refusal), () => { }).GetAwaiter().GetResult();
                require(result == refusal && output.ToString() == click.Encode() + output.NewLine, "Unexpected commit.");
            }
        });
        test("A changed target cancels the prepared action", () =>
        {
            var output = new StringWriter();
            int checks = 0;
            try
            {
                click.ExchangeAsync(output, new StringReader("ready\ndone"), () =>
                {
                    if (++checks == 2) throw new OperationCanceledException();
                }).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                require(output.ToString() == click.Encode() + output.NewLine, "Stale commit.");
                return;
            }
            throw new Exception("No target check before commit.");
        });
        test("Only a confirmed commit succeeds", () =>
        {
            var output = new StringWriter();
            var result = click.ExchangeAsync(output, new StringReader("ready\ndone"), () => { }).GetAwaiter().GetResult();
            require(result == "done" && output.ToString() == click.Encode() + output.NewLine + "commit" + output.NewLine, "Wrong action count.");
        });
        test("Disconnect or unexpected response never retries or requests fallback", () =>
        {
            foreach (var replies in new[] { "", "done", "ready\n", "ready\nunsupported", "ready\nready" })
            {
                var output = new StringWriter();
                try { click.ExchangeAsync(output, new StringReader(replies), () => { }).GetAwaiter().GetResult(); }
                catch (IOException)
                {
                    var expected = click.Encode() + output.NewLine + (replies.StartsWith("ready") ? "commit" + output.NewLine : "");
                    require(output.ToString() == expected, "Operation retried.");
                    continue;
                }
                throw new Exception("Unconfirmed action accepted.");
            }
        });
    }
}
