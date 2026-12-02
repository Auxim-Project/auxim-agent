using System.Globalization;
using System.Text;
using System.Text.Json;
using Auxim.Core.Approval;

namespace Auxim.Cli.Interactive;

internal static class ApprovalRenderer
{
    private static readonly (int Number, string Label)[] LegacyOptions =
        [(1, "Allow once"), (2, "Always allow"), (3, "Deny and give feedback")];
    private static readonly (int Number, string Label)[] ContextOptions =
        [LegacyOptions[0], LegacyOptions[2]];

    internal static int SelectOption(bool allowRemember, int selected, ConsoleKey key)
    {
        var options = allowRemember ? LegacyOptions : ContextOptions;
        return key switch
        {
            ConsoleKey.D1 or ConsoleKey.NumPad1 => 0,
            ConsoleKey.D2 or ConsoleKey.NumPad2 => allowRemember ? 1 : -1,
            ConsoleKey.D3 or ConsoleKey.NumPad3 => options.Length - 1,
            ConsoleKey.UpArrow => selected < 0 ? options.Length - 1 : Math.Max(0, selected - 1),
            ConsoleKey.DownArrow => Math.Min(options.Length - 1, selected + 1),
            _ => selected,
        };
    }

    public static async Task<ApprovalResponse> PromptAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken,
        InteractiveView? view = null,
        bool allowRemember = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var mouse = TerminalMouse.SuspendAlternateScroll();
        using var inputOwner = TerminalInput.BeginApproval(out var inputFailure);
        if (inputOwner is null) return ApprovalResponse.Deny(inputFailure ?? "Safe terminal input is unavailable.");

        var options = allowRemember ? LegacyOptions : ContextOptions;
        var keys = allowRemember ? "1/2/3" : "1/3";
        var details = Describe(request, allowRemember);
        var panel = view?.CanEmbedApproval == true ? new ApprovalPanel(view, details, options) : null;
        var compact = panel is null && view?.UsesFixedLayout == true;
        // Alternate buffers may have no native scrollback. In compact fallback
        // keep every detail reachable with PgUp/PgDn using a plain console pager.
        if (compact) EnsureCompactFits();
        var viewport = new TranscriptViewport();
        var pageHeight = 0;
        (int Width, int Height) compactSize = default;
        var selected = allowRemember ? 0 : -1;
        try
        {
            if (compact) view!.SuspendLayout(clear: false);
            if (panel is null && !compact) PrintDetails(details, options, keys);
            Draw();

            while (true)
            {
                var input = await TerminalInput.ReadAsync(TerminalInputPolicy.Approval, cancellationToken,
                    panel is not null ? Draw : compact ? RefreshCompact : null);
                cancellationToken.ThrowIfCancellationRequested();
                if (input.Kind is TerminalInputEventKind.PasteStarted or TerminalInputEventKind.Paste
                    or TerminalInputEventKind.ControlSequence or TerminalInputEventKind.EndOfInput)
                    return ApprovalResponse.Deny("Pasted, ambiguous, or closed terminal input cannot confirm approval. Retry with keyboard input.");
                if (!allowRemember && input.Kind == TerminalInputEventKind.Ignored && selected >= 0)
                {
                    // An unrecognized key must not leave a previous choice armed for Enter.
                    selected = -1;
                    Draw();
                }
                if (input.Kind != TerminalInputEventKind.Key) continue;

                switch (input.Key.Key)
                {
                    case ConsoleKey.PageUp:
                    case ConsoleKey.PageDown:
                        var direction = input.Key.Key == ConsoleKey.PageUp ? -1 : 1;
                        if (panel is not null) panel.Scroll(direction);
                        else if (!compact || !viewport.ScrollClamped(direction * pageHeight, pageHeight)) continue;
                        break;
                    case ConsoleKey.Enter:
                        if (selected < 0) continue;
                        var decision = options[selected].Number;
                        if (decision == 3) return ReadFeedback(panel, cancellationToken);
                        return ApprovalResponse.Allow(remember: decision == 2);
                    default:
                        var next = SelectOption(allowRemember, selected, input.Key.Key);
                        if (next == selected) continue;
                        selected = next;
                        break;
                }
                Draw();
            }
        }
        finally
        {
            if (panel is not null) view!.EndApprovalPanel();
            else if (compact) view!.RestoreLayout(restoreMouse: false);
        }

        void RefreshCompact()
        {
            EnsureCompactFits();
            if (compactSize != (Console.WindowWidth, Console.WindowHeight)) Draw();
        }

        void Draw()
        {
            var choice = selected < 0 ? "Decision: select 1 Allow once or 3 Deny"
                : $"Decision: {options[selected].Number}. {options[selected].Label}";
            if (panel is not null) panel.Draw(selected);
            else if (compact)
            {
                InteractiveScreen.Clear();
                // Wrap before paging. Reserve space for every choice and the
                // active decision even on a narrow terminal.
                compactSize = (Console.WindowWidth, Console.WindowHeight);
                var width = Math.Max(1, compactSize.Width - 1);
                var height = Math.Max(1, compactSize.Height);
                var instructions = TerminalTextLayout.Wrap($"{keys} select · Enter confirms", width);
                var choiceRows = TerminalTextLayout.Wrap(choice, width);
                pageHeight = Math.Max(1, height - instructions.Count - choiceRows.Count - 3);
                viewport.Reflow(details.SelectMany(line => TerminalTextLayout.Wrap(line, width)).ToArray(),
                    pageHeight, followBottom: false);
                Console.WriteLine("SAFETY REVIEW");
                foreach (var line in viewport.GetVisibleLines(pageHeight)) Console.WriteLine(line);
                Console.WriteLine($"PgUp/Dn {viewport.Offset + 1}/{viewport.TotalLines}");
                foreach (var line in instructions.Concat(choiceRows)) Console.WriteLine(line);
            }
            else
            {
                // Keep details in native scrollback. Selection changes never erase it.
                Console.WriteLine(choice);
            }
        }
    }

    private static void EnsureCompactFits()
    {
        if (Console.WindowHeight < 10 || Console.WindowWidth < 24)
            throw new InvalidOperationException("Terminal is too small to review the approval. Resize and retry.");
    }

    private static ApprovalResponse ReadFeedback(ApprovalPanel? panel, CancellationToken token)
    {
        if (panel is null) Console.Write(Ansi.Warning("Feedback for the model: "));
        var reason = new LineEditor([], _ => [], inputLayout: panel is null ? null : _ => panel.DrawFeedback())
            .ReadLine("", "", inputPolicy: TerminalInputPolicy.Feedback, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        return ApprovalResponse.Deny(string.IsNullOrWhiteSpace(reason) ? "User denied this tool call." : reason.Trim());
    }

    private static void PrintDetails(IReadOnlyList<string> details, IReadOnlyList<(int Number, string Label)> options, string keys)
    {
        Console.WriteLine();
        Console.WriteLine(Ansi.Warning("SAFETY REVIEW · Tool approval required"));
        foreach (var line in details) Console.WriteLine(line);
        foreach (var (number, label) in options)
            Console.WriteLine($"  {number}. {label}");
        Console.WriteLine($"Up/Down or {keys} selects · Enter confirms · Ctrl+C cancels");
    }

    private static IReadOnlyList<string> Describe(ApprovalRequest request, bool allowRemember)
    {
        var lines = new List<string>
        {
            $"Tool: {Display(request.ToolName)}",
            $"Request: {Display(request.RequestId)}",
            "Risk: This tool can modify files, run commands, or change state.",
            allowRemember ? "Always allow remembers the requested resource permissions for future calls."
                : "Approval applies only to this tool call.",
            "Arguments:"
        };
        foreach (var (key, value) in request.Arguments)
        {
            var valueText = value switch
            {
                null => "(null)",
                string { Length: 0 } => "(empty string)",
                string str => str,
                JsonElement { ValueKind: JsonValueKind.String } json => json.GetString() ?? "",
                JsonElement json => json.GetRawText(),
                _ => JsonSerializer.Serialize(value)
            };
            lines.Add($"  {Display(key)}: {Display(valueText)}");
        }

        lines.Add("Resources:");
        foreach (var access in request.ResourceAccesses)
            lines.Add($"  {Display(access.Action.ToString())}  {Display(access.Resource.ToString())}");
        return lines;
    }

    // Approval data is untrusted. Show control and format characters as text
    // rather than permitting terminal commands or invisible direction changes.
    private static string Display(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                result.Append(rune.Value <= 0xffff ? $"\\u{rune.Value:x4}" : $"\\U{rune.Value:x8}");
            else if (rune.Value == '\\') result.Append("\\\\");
            else result.Append(rune.ToString());
        }
        return result.ToString();
    }
}
