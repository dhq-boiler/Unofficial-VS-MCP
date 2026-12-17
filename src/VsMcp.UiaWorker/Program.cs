using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using VsMcp.Uia;
using Automation = Interop.UIAutomationClient;

namespace VsMcp.UiaWorker;

internal static class Program
{
    private const int NameProperty = 30005, AutomationIdProperty = 30011, ProcessIdProperty = 30002;
    private const int IsInvokeAvailable = 30031, InvokePattern = 10000, ValuePattern = 10002;

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (!Console.IsInputRedirected || !Console.IsOutputRedirected || args.Length != 4) return 1;
            using var parent = Process.GetProcessById(int.Parse(args[0]));
            using var target = Process.GetProcessById(int.Parse(args[1]));
            var window = new IntPtr(long.Parse(args[2]));
            if (target.StartTime.ToUniversalTime().Ticks != long.Parse(args[3])) return 1;
            foreach (var process in new[] { parent, target })
            {
                // An STA blocked in a provider or ReadLine cannot poll for process exit.
                process.Exited += (_, __) => Environment.Exit(0);
                process.EnableRaisingEvents = true;
                if (process.HasExited) return 1;
            }

            // A managed UIA lookup first can bind this process to a focus-enabled connection.
            var client = (Automation.IUIAutomation2)new Automation.CUIAutomation8();
            client.AutoSetFocus = 0;
            if (client.AutoSetFocus != 0) return 1;
            string line;
            while ((line = Console.ReadLine()) != null)
            {
                var request = UiaRequest.Decode(line);
                bool Valid() => Stopwatch.GetTimestamp() < request.Deadline && !target.HasExited &&
                    GetWindowThreadProcessId(window, out int owner) != 0 && owner == target.Id;
                if (!Valid()) return 1;
                var root = client.ElementFromHandle(window);
                var condition = client.CreateAndCondition(
                    client.CreatePropertyCondition(request.ByName ? NameProperty : AutomationIdProperty, request.Selector),
                    client.CreatePropertyCondition(ProcessIdProperty, target.Id));
                var matches = root.FindAll(Automation.TreeScope.TreeScope_Descendants, condition);
                // WPF exposes a button caption as a second node with the same Name.
                // Duplicate AutomationIds must stay ambiguous even if only one can invoke.
                if (request.ByName && matches.Length > 1)
                {
                    var invokable = client.CreatePropertyCondition(IsInvokeAvailable, true);
                    matches = root.FindAll(Automation.TreeScope.TreeScope_Descendants,
                        client.CreateAndCondition(condition, invokable));
                }
                if (matches.Length != 1) { Console.WriteLine("ambiguous"); continue; }
                var element = matches.GetElement(0);
                bool Enabled() => element.CurrentProcessId == target.Id && element.CurrentIsEnabled != 0 &&
                    element.CurrentIsPassword == 0;
                if (!Enabled()) { Console.WriteLine("protected"); continue; }

                Action perform;
                if (request.Value == null)
                {
                    var invoke = (object)element.GetCurrentPattern(InvokePattern) as Automation.IUIAutomationInvokePattern;
                    if (invoke == null) { Console.WriteLine("unsupported"); continue; }
                    perform = invoke.Invoke;
                }
                else
                {
                    var value = (object)element.GetCurrentPattern(ValuePattern) as Automation.IUIAutomationValuePattern;
                    if (value == null || value.CurrentIsReadOnly != 0)
                    { Console.WriteLine("readonly"); continue; }
                    perform = () => value.SetValue(request.Value);
                }

                // The session may have ended while the provider was resolving the element.
                Console.WriteLine("ready");
                if (Console.ReadLine() != "commit" || !Enabled() || !Valid()) return 1;
                perform();
                Console.WriteLine("done");
                GC.KeepAlive(client);
            }
            return 0;
        }
        catch (Exception)
        {
            // Provider errors can contain text supplied by the caller.
            return 1;
        }
    }
}
