// Shared by the Hub and the Node (linked source, not a package): compact, colored console output.
// Colors follow the NO_COLOR convention (https://no-color.org) and can be forced off with AEX_COLOR=0.
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace AgentExchange.Terminal;

/// <summary>ANSI styling helpers; every method returns the plain text when color is disabled.</summary>
public static class Ansi
{
    public static bool Enabled { get; set; } =
        Environment.GetEnvironmentVariable("NO_COLOR") is null
        && Environment.GetEnvironmentVariable("AEX_COLOR") != "0";

    public static string Dim(string s) => Wrap(s, "2");

    public static string Bold(string s) => Wrap(s, "1");

    public static string Red(string s) => Wrap(s, "31");

    public static string Green(string s) => Wrap(s, "32");

    public static string Yellow(string s) => Wrap(s, "33");

    public static string Blue(string s) => Wrap(s, "34");

    public static string Magenta(string s) => Wrap(s, "35");

    public static string Cyan(string s) => Wrap(s, "36");

    public static string BoldGreen(string s) => Wrap(s, "1;32");

    public static string BoldYellow(string s) => Wrap(s, "1;33");

    public static string BoldCyan(string s) => Wrap(s, "1;36");

    /// <summary>
    /// Last 8 hex chars of a UUID. Ids are UUIDv7, whose leading chars are a timestamp shared by everything
    /// created in the same moment; the tail is random, so it is what tells ids apart in a log.
    /// </summary>
    public static string ShortId(Guid id) => id.ToString("N")[^8..];

    /// <summary>Make console output UTF-8 so arrows and icons survive redirection to log files.</summary>
    public static void UseUtf8Console() => Console.OutputEncoding = new UTF8Encoding(false);

    private static string Wrap(string s, string code) => Enabled ? $"\u001b[{code}m{s}\u001b[0m" : s;
}

/// <summary>
/// One line per entry: <c>HH:mm:ss.fff LVL category  message</c>. Entries from the
/// <see cref="ActivityCategory"/> category (what agents actually did) are highlighted; framework categories
/// are dimmed so they recede.
/// </summary>
public sealed class AexConsoleFormatter() : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "aex";

    /// <summary>Logger category for user-meaningful events (messages, receipts, claims, sessions, hints).</summary>
    public const string ActivityCategory = "AgentExchange.Activity";

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        var message = logEntry.Formatter(logEntry.State, logEntry.Exception);
        if (string.IsNullOrEmpty(message) && logEntry.Exception is null)
        {
            return;
        }

        var activity = logEntry.Category == ActivityCategory;
        var framework = logEntry.Category.StartsWith("Microsoft.", StringComparison.Ordinal) || logEntry.Category.StartsWith("System.", StringComparison.Ordinal);

        var line = new StringBuilder(message.Length + 48);
        line.Append(Ansi.Dim(DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture))).Append(' ');
        line.Append(activity ? Ansi.BoldCyan("ACT") : Level(logEntry.LogLevel)).Append(' ');
        if (!activity)
        {
            var category = ShortCategory(logEntry.Category);
            line.Append(framework ? Ansi.Dim(category) : Ansi.Blue(category)).Append(' ');
        }

        line.Append(activity ? Ansi.Bold(message)
            : framework ? Ansi.Dim(message)
            : logEntry.LogLevel >= LogLevel.Warning ? Ansi.Yellow(message)
            : message);
        textWriter.WriteLine(line.ToString());

        if (logEntry.Exception is not null)
        {
            if (ShowStacks)
            {
                foreach (var exLine in logEntry.Exception.ToString().Split('\n'))
                {
                    textWriter.WriteLine(Ansi.Dim("    " + exLine.TrimEnd()));
                }
            }
            else
            {
                textWriter.WriteLine("    " + Ansi.Yellow("⚠ " + Summarise(logEntry.Exception)) + Ansi.Dim("  (AEX_LOG_STACKS=1 for the stack trace)"));
            }
        }
    }

    /// <summary>Full stack traces only on request; the console shows one line per exception.</summary>
    public static bool ShowStacks { get; set; } = Environment.GetEnvironmentVariable("AEX_LOG_STACKS") == "1";

    /// <summary>Innermost exception as <c>Type: message</c> on one line (e.g. the Npgsql error behind an EF wrapper).</summary>
    public static string Summarise(Exception exception)
    {
        var inner = exception;
        while (inner.InnerException is not null)
        {
            inner = inner.InnerException;
        }

        var message = inner.Message.ReplaceLineEndings(" ").Trim();
        if (message.Length > 200)
        {
            message = message[..197] + "...";
        }

        return ReferenceEquals(inner, exception)
            ? $"{inner.GetType().Name}: {message}"
            : $"{inner.GetType().Name}: {message} (via {exception.GetType().Name})";
    }

    private static string Level(LogLevel level) => level switch
    {
        LogLevel.Trace => Ansi.Dim("TRC"),
        LogLevel.Debug => Ansi.Dim("DBG"),
        LogLevel.Information => Ansi.Green("INF"),
        LogLevel.Warning => Ansi.BoldYellow("WRN"),
        LogLevel.Error => Ansi.Red("ERR"),
        LogLevel.Critical => Ansi.Red("CRT"),
        _ => "   ",
    };

    private static string ShortCategory(string category)
    {
        var dot = category.LastIndexOf('.');
        var name = dot >= 0 ? category[(dot + 1)..] : category;
        return name.Length > 18 ? name[..18] : name.PadRight(18);
    }
}

public static class AexConsoleLoggingExtensions
{
    /// <summary>Replace the default console output with the compact AgentExchange formatter.</summary>
    public static ILoggingBuilder AddAexConsole(this ILoggingBuilder logging)
    {
        Ansi.UseUtf8Console();
        logging.ClearProviders();
        logging.AddConsole(o => o.FormatterName = AexConsoleFormatter.FormatterName);
        logging.AddConsoleFormatter<AexConsoleFormatter, ConsoleFormatterOptions>();
        return logging;
    }
}
