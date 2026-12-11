namespace DriveInventory;

/// <summary>Operator key at the end of a live step: Enter = record / continue, Skip = skip or stop the step.</summary>
public enum LiveKey { Enter, Skip }

/// <summary>
/// Everything Core needs from the person running it. The console tool implements it with prompts and a redrawn
/// status line (ConsoleOperator); a GUI would use dialogs, a live panel and a Stop button.
/// Core calls these on its own thread and blocks until they return, so a GUI runs Core on a worker thread.
/// </summary>
public interface IOperator
{
    // ---------------------------------------------------------------- output

    /// <summary>Text without a line end; the line is finished by a later Write / WriteLine.</summary>
    void Write(string text);

    /// <summary>A line of progress, result or note text. Leading spaces are part of the text (console indentation).</summary>
    void WriteLine(string text = "");

    /// <summary>A section heading with instructions for the operator, e.g. "--- 1. Power ---".</summary>
    void Step(string title, params string[] lines);

    // ---------------------------------------------------------------- input

    /// <summary>Free text answer, trimmed; "" if there is no answer (input closed).</summary>
    string Ask(string prompt);

    /// <summary>
    /// Yes / no question; the prompt shows the default ("[y/N]" or "[Y/n]").
    /// No answer means the default; otherwise only an answer starting with y / Y means yes.
    /// </summary>
    bool Confirm(string prompt, bool defaultYes);

    /// <summary>
    /// Show render() repeatedly (every intervalMs) until the operator records (Enter) or skips (S),
    /// or until autoStop() returns true, which counts as Enter. render() and autoStop() read the drive.
    /// </summary>
    LiveKey Live(Func<string> render, Func<bool>? autoStop = null, int intervalMs = 200);

    /// <summary>
    /// Call stop when the operator asks to stop everything (Ctrl+C in the console, a Stop button in a GUI),
    /// until the returned object is disposed.
    /// </summary>
    IDisposable OnStopRequest(Action stop);
}
