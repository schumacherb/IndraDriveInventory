namespace DriveInventory.Tests;

/// <summary>Operator key at the end of a live step.</summary>
public enum LiveKey { Enter, Skip }

/// <summary>Redraws one status line until the operator presses Enter (record/continue) or S (skip).</summary>
public static class Live
{
    public static LiveKey Run(Func<string> render, Func<bool>? autoStop = null, int intervalMs = 200)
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

    public static void Step(string title, params string[] lines)
    {
        Console.WriteLine();
        Console.WriteLine($"  --- {title} ---");
        foreach (var l in lines) Console.WriteLine($"  {l}");
    }

    public static string F(double? v, string unit = "V") => v is null ? "n/a" : $"{v.Value:F1} {unit}";
    public static string F3(double? v) => v is null ? "n/a" : $"{v.Value:+0.000;-0.000;0.000} V";
    public static string Csv(double? v, string fmt = "F1") =>
        v?.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture) ?? "";
}
