using System.Text;
using Gerris.Core.Results;

namespace Gerris.Tools.Execution;

/// <summary>
/// Splits a launch profile's <c>commandLineArgs</c> string into arguments, with the Windows C runtime rules that Visual
/// Studio applies to that property:
/// <list type="bullet">
/// <item>Space, tab, CR and LF separate arguments outside quotes; a run of them is one separator.</item>
/// <item>A double quote starts or ends a quoted section, and the quotes themselves are removed. Separators inside quotes are kept. <c>""</c> is an empty argument.</item>
/// <item>Backslashes are literal unless they precede a quote: 2n backslashes then a quote give n backslashes and a quote that toggles quoting; 2n+1 backslashes then a quote give n backslashes and a literal quote.</item>
/// <item>A doubled quote inside quotes is not an escape; every quote toggles quoting.</item>
/// <item>An unterminated quote is an error (<c>invalid_argument</c>), never silently closed.</item>
/// </list>
/// </summary>
public static class CommandLineArguments
{
    public static OperationResult<IReadOnlyList<string>> Split(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var arguments = new List<string>();
        var current = new StringBuilder();
        var inArgument = false;
        var quoted = false;
        var i = 0;
        while (i < commandLine.Length)
        {
            var c = commandLine[i];
            if (c == '\\')
            {
                var start = i;
                while (i < commandLine.Length && commandLine[i] == '\\')
                {
                    i++;
                }

                var count = i - start;
                inArgument = true;
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', count / 2);
                    if (count % 2 == 1)
                    {
                        current.Append('"');
                    }
                    else
                    {
                        quoted = !quoted;
                    }

                    i++;
                }
                else
                {
                    current.Append('\\', count);
                }

                continue;
            }

            if (c == '"')
            {
                inArgument = true;
                quoted = !quoted;
            }
            else if (!quoted && c is ' ' or '\t' or '\r' or '\n')
            {
                if (inArgument)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                    inArgument = false;
                }
            }
            else
            {
                inArgument = true;
                current.Append(c);
            }

            i++;
        }

        if (quoted)
        {
            return OperationResult<IReadOnlyList<string>>.Failure(ErrorCodes.InvalidArgument, "The command line has an unterminated quotation mark.");
        }

        if (inArgument)
        {
            arguments.Add(current.ToString());
        }

        return OperationResult.Success<IReadOnlyList<string>>(arguments);
    }
}
