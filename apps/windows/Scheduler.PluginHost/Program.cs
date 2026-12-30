using System.Text;
using System.Text.Json;
using Jint;
using Jint.Runtime.Interop;

// One process, one invocation. All inputs arrive over stdin after the parent attaches a
// memory-limited, single-process job. Network grants come from the reviewed manifest only.
Console.InputEncoding = new UTF8Encoding(false, true);
Console.OutputEncoding = new UTF8Encoding(false);
try
{
    var request = JsonSerializer.Deserialize<Invocation>(Console.ReadLine() ?? "");
    if (request is null || request.Script.Length is 0 or > 262144 || request.Input.Length > 8388608)
        return 1;

    using var pipe = new BinaryWriter(Console.OpenStandardOutput());
    using var js = new Engine(options =>
    {
        options.Strict().DisableStringCompilation().LimitRecursion(70).MaxStatements(600000)
            .TimeoutInterval(TimeSpan.FromSeconds(request.Network ? 20 : 2)).LimitMemory(32 * 1024 * 1024);
        options.Interop.Enabled = false;
        options.Interop.AllowGetType = false;
        options.Interop.AllowSystemReflection = false;
        options.Interop.AllowWrite = false;
        options.Modules.RegisterRequire = false;
        options.Constraints.MaxArraySize = 100000;
        options.Constraints.RegexTimeout = TimeSpan.FromMilliseconds(100);
    });
    if (request.Network)
    {
        // Only primitive strings cross the pipe. The parent owns the grants, cookies and HTTP client.
        ClrFunction Bridge(byte operation) => new(js, "send", (_, args) =>
        {
            if (args.Length != 1 || !args[0].IsString()) throw new InvalidOperationException();
            var data = args[0].AsString();
            if (data.Length > 1048576) throw new InvalidOperationException();
            byte[] bytes = Encoding.UTF8.GetBytes(data);
            pipe.Write(operation);
            pipe.Write(bytes.Length);
            pipe.Write(bytes);
            pipe.Flush();
            return Console.ReadLine() ?? throw new EndOfStreamException();
        });
        js.SetValue("__send", Bridge(1));
        js.Execute("""
            const http = ((send, parse, stringify) => Object.freeze({
                request(options) { return parse(send(stringify(options))); }
            }))(__send, JSON.parse, JSON.stringify);
            __send = undefined;
            """);
        if (request.WebLogin)
        {
            js.SetValue("__session", Bridge(2));
            js.SetValue("__logout", Bridge(3));
            js.Execute("""
                const session = ((send, logout, parse, stringify) => Object.freeze({
                    request(options) { return parse(send(stringify(options))); },
                    logout() { return parse(logout("")); }
                }))(__session, __logout, JSON.parse, JSON.stringify);
                __session = __logout = undefined;
                """);
        }
    }
    js.SetValue("__input", request.Input);
    string output = js.Evaluate(request.Script + "\n;JSON.stringify(run(JSON.parse(__input)));").AsString();
    if (output.Length is 0 or > 1048576 || Encoding.UTF8.GetByteCount(output) > 1048576)
        return 2;
    pipe.Write((byte)0);
    pipe.Write(Encoding.UTF8.GetBytes(output));
    return 0;
}
catch (Exception)
{
    // Syntax errors may quote parts of the source, schedule or user input. Never log them.
    return 3;
}

internal sealed record Invocation(string Script, string Input, bool Network, bool WebLogin);
