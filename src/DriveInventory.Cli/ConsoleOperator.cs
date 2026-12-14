namespace DriveInventory;

/// <summary>The console operator: prompts on the console and a status line redrawn in place.</summary>
public sealed class ConsoleOperator : IOperator
{
    public void Write(string text) => Console.Write(text);

    public void WriteLine(string text = "") => Console.WriteLine(text);

    public void Step(string title, params string[] lines)
    {
        Console.WriteLine();
        Console.WriteLine($"  --- {title} ---");
        foreach (var l in lines) Console.WriteLine($"  {l}");
    }

    public string Ask(string prompt)
    {
        Console.Write(prompt);
        return (Console.ReadLine() ?? "").Trim();
    }

    public bool Confirm(string prompt, bool defaultYes)
    {
        var a = Ask(prompt);
        if (a.Length == 0) return defaultYes;
        return a.StartsWith("y", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Redraws one status line until the operator presses Enter (record/continue) or S (skip).</summary>
    public LiveKey Live(Func<string> render, Func<bool>? autoStop = null, int intervalMs = 200)
    {
        // Without an interactive console (input redirected), fall back to a line prompt - unless the step ends by
        // itself (autoStop), in which case it just runs without reading keys.
        bool keys = !Console.IsInputRedirected;
        if (!keys && autoStop is null)
        {
            Console.WriteLine("  " + render());
            var line = (Console.ReadLine() ?? "").Trim();
            return line.Equals("s", StringComparison.OrdinalIgnoreCase) ? LiveKey.Skip : LiveKey.Enter;
        }

        int lastLen = 0;
        while (true)
        {
            string text = "  " + render();
            Console.Write("\r" + text.PadRight(lastLen));
            lastLen = text.Length;

            if (autoStop?.Invoke() == true) { Console.WriteLine(); return LiveKey.Enter; }

            var until = Environment.TickCount64 + intervalMs;
            while (Environment.TickCount64 < until)
            {
                if (keys && Console.KeyAvailable)
                {
                    var k = Console.ReadKey(intercept: true);
                    if (k.Key == ConsoleKey.Enter) { Console.WriteLine(); return LiveKey.Enter; }
                    if (k.Key == ConsoleKey.S) { Console.WriteLine(); return LiveKey.Skip; }
                }
                Thread.Sleep(20);
            }
        }
    }

    /// <summary>Ctrl+C calls stop (and does not end the program) until the returned object is disposed.</summary>
    public IDisposable OnStopRequest(Action stop)
    {
        ConsoleCancelEventHandler onCtrlC = (_, e) => { e.Cancel = true; stop(); };
        Console.CancelKeyPress += onCtrlC;
        return new Unhook(() => Console.CancelKeyPress -= onCtrlC);
    }

    private sealed class Unhook(Action undo) : IDisposable
    {
        private Action? _undo = undo;
        public void Dispose() { _undo?.Invoke(); _undo = null; }
    }
}
