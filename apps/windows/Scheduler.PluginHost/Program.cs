using System.Text;
using System.Text.Json;
using Jint;

// One process, one invocation. All inputs arrive over stdin after the parent attaches a
// memory-limited, single-process job. No plugin paths, CLR objects or host delegates cross it.
Console.InputEncoding = new UTF8Encoding(false, true);
Console.OutputEncoding = new UTF8Encoding(false);
try
{
    var request = JsonSerializer.Deserialize<Invocation>(Console.OpenStandardInput());
    if (request is null || request.Script.Length is 0 or > 262144 || request.Input.Length > 8388608)
        return 1;

    using var js = new Engine(options =>
    {
        options.Strict().DisableStringCompilation().LimitRecursion(70).MaxStatements(600000)
            .TimeoutInterval(TimeSpan.FromSeconds(2)).LimitMemory(32 * 1024 * 1024);
        options.Interop.Enabled = false;
        options.Interop.AllowGetType = false;
        options.Interop.AllowSystemReflection = false;
        options.Interop.AllowWrite = false;
        options.Modules.RegisterRequire = false;
        options.Constraints.MaxArraySize = 100000;
        options.Constraints.RegexTimeout = TimeSpan.FromMilliseconds(100);
    });
    js.SetValue("__input", request.Input);
    string output = js.Evaluate(request.Script + "\n;JSON.stringify(run(JSON.parse(__input)));").AsString();
    if (output.Length is 0 or > 1048576 || Encoding.UTF8.GetByteCount(output) > 1048576)
        return 2;
    Console.Write(output);
    return 0;
}
catch (Exception)
{
    // Syntax errors may quote parts of the source, schedule or user input. Never log them.
    return 3;
}

internal sealed record Invocation(string Script, string Input);
