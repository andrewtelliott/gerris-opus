using System.Diagnostics;
using System.Text;
using System.Text.Json;

// Operations run in order; each argument is one operation:
//   out:<text>           write text + LF to stdout          err:<text>   write text + LF to stderr
//   readline             read one stdin line, print "got:<line>"
//   echo                 echo every stdin line as "echo:<line>" until EOF
//   flood:<bytes>:<out|err>  write <bytes> bytes of 'x' (LF every 100) to the stream
//   env:<NAME>           print the variable value ("<unset>" if missing)
//   pwd                  print the working directory
//   pid                  print the process id
//   spawn-child          start a child fake process that sleeps forever (inheriting stdout/stderr); print "child:<pid>"
//   wait                 block until stdin reaches EOF
//   sleep:<ms>           pause
//   sleep-forever        block until killed
//   exit:<code>          exit immediately with <code>
//   lsp:<label>          serve framed LSP on stdin/stdout (see LspMode.cs); completion returns one item <label>
//   lsp-record:<log>     as lsp, asks for save with text and *.demo watchers, and logs received notifications to <log>
//   dap:<label>          serve framed DAP on stdin/stdout (see DapMode.cs); stops at the first breakpoint, writes <label> as output on continue
// Special form: "argv" as the first argument prints the remaining arguments as a JSON array.
var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

if (args is ["argv", .. var rest])
{
    stdout.WriteLine(JsonSerializer.Serialize(rest, FakeJson.Default.StringArray));
    return 0;
}

foreach (var operation in args)
{
    var (name, value) = operation.IndexOf(':') is var colon and >= 0 ? (operation[..colon], operation[(colon + 1)..]) : (operation, "");
    switch (name)
    {
        case "out":
            stdout.WriteLine(value);
            break;
        case "err":
            stderr.WriteLine(value);
            break;
        case "readline":
            stdout.WriteLine("got:" + stdin.ReadLine());
            break;
        case "echo":
            while (stdin.ReadLine() is { } line)
            {
                stdout.WriteLine("echo:" + line);
            }

            break;
        case "flood":
        {
            var parts = value.Split(':');
            var target = parts[1] == "err" ? stderr : stdout;
            var remaining = long.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
            var block = string.Concat(Enumerable.Repeat(new string('x', 99) + "\n", 100));
            while (remaining > 0)
            {
                var chunk = (int)Math.Min(remaining, block.Length);
                target.Write(block.AsSpan(0, chunk));
                remaining -= chunk;
            }

            break;
        }

        case "env":
            stdout.WriteLine(Environment.GetEnvironmentVariable(value) ?? "<unset>");
            break;
        case "pwd":
            stdout.WriteLine(Environment.CurrentDirectory);
            break;
        case "pid":
            stdout.WriteLine(Environment.ProcessId);
            break;
        case "spawn-child":
        {
            // The child inherits this process's stdout/stderr, so the parent's pipes stay open while it lives:
            // only killing the whole tree lets a reader see end-of-file.
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            psi.ArgumentList.Add("sleep-forever");
            var child = Process.Start(psi)!;
            stdout.WriteLine("child:" + child.Id);
            break;
        }

        case "wait":
            while (stdin.Read() >= 0)
            {
            }

            break;
        case "sleep":
            Thread.Sleep(int.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
            break;
        case "sleep-forever":
            Thread.Sleep(Timeout.Infinite);
            break;
        case "exit":
            return int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        case "lsp":
            Gerris.FakeProcess.LspMode.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), value);
            return 0;
        case "lsp-record":
            Gerris.FakeProcess.LspMode.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), "recorded", logPath: value);
            return 0;
        case "dap":
            Gerris.FakeProcess.DapMode.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), value);
            return 0;
        default:
            stderr.WriteLine($"unknown operation '{operation}'");
            return 64;
    }
}

return 0;

[System.Text.Json.Serialization.JsonSerializable(typeof(string[]))]
internal sealed partial class FakeJson : System.Text.Json.Serialization.JsonSerializerContext;
