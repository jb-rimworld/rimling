using System.Collections.Generic;
using System.Text;

namespace Rimling.Cli
{
    // Builds ProcessStartInfo.Arguments.
    // Mono (RimWorld's System.dll) hands the Arguments string to its native process launcher, which
    // splits it with g_shell_parse_argv on macOS/Linux and passes it to CreateProcess on Windows
    // (research/cli-motors.md §F). ArgumentList is NOT used: Mono would re-join it with Windows rules,
    // which the Unix splitter misreads for backslashes and single quotes.
    // Unix: every argument is wrapped in double quotes and only '"' and '\' are escaped. Both the
    // glib and eglib splitters turn \" into " and \\ into \ inside double quotes and never expand $ or
    // backticks, so any text survives unchanged ("" = empty argument).
    // Callers still avoid spaces/long texts in arguments (files and stdin are used instead).
    public static class CliArgs
    {
        public static string Join(IList<string> args)
        {
            var sb = new StringBuilder(256);
            if (args == null) return "";
            bool win = CliPaths.IsWindows;
            foreach (var a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                if (win) AppendWindows(sb, a ?? "");
                else AppendPosix(sb, a ?? "");
            }
            return sb.ToString();
        }

        static void AppendPosix(StringBuilder sb, string a)
        {
            sb.Append('"');
            foreach (char c in a)
            {
                if (c == '"' || c == '\\') sb.Append('\\');
                sb.Append(c);
            }
            sb.Append('"');
        }

        // Same rules as .NET's PasteArguments.AppendArgument (CommandLineToArgvW compatible).
        static void AppendWindows(StringBuilder sb, string a)
        {
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
            {
                sb.Append(a);
                return;
            }
            sb.Append('"');
            int i = 0;
            while (i < a.Length)
            {
                char c = a[i++];
                if (c == '\\')
                {
                    int n = 1;
                    while (i < a.Length && a[i] == '\\') { i++; n++; }
                    if (i == a.Length) sb.Append('\\', n * 2);
                    else if (a[i] == '"') { sb.Append('\\', n * 2 + 1); sb.Append('"'); i++; }
                    else sb.Append('\\', n);
                }
                else if (c == '"') sb.Append("\\\"");
                else sb.Append(c);
            }
            sb.Append('"');
        }

        // Quoting for a real POSIX shell script (single quotes).
        public static string ShellQuote(string a)
        {
            return "'" + (a ?? "").Replace("'", "'\\''") + "'";
        }

        // Quoting for a Windows .cmd script line.
        public static string CmdQuote(string a)
        {
            return "\"" + (a ?? "").Replace("\"", "\"\"") + "\"";
        }
    }
}
