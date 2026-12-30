using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Scheduler.Client.Models;
using Scheduler.Client.Modules;
using Scheduler.Client.Services;

internal static class ModuleTests
{
    private static readonly string Examples = Path.Combine(AppContext.BaseDirectory, "PluginSamples");
    private static string FileIn(string name) => Path.Combine(Examples, name);

    private sealed class Scope : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("Scheduler.ModuleTests.");
        public string Root => Path.Combine(_temp.FullName, "modules");
        public string Db => Path.Combine(_temp.FullName, "calendar.db");
        public ModuleCatalog Catalog { get; }
        public Scope() => Catalog = new(Root);
        public void Dispose() => _temp.Delete(true);
    }

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }

    private static void Reject(Action callback, string reason)
    {
        try { callback(); }
        catch (PluginException ex) when (ex.Code == reason) { return; }
        throw new InvalidOperationException("Expected " + reason);
    }

    private static async Task Unavailable(Func<Task> callback)
    {
        try { await callback(); }
        catch (DaemonApiException e) when (e.StatusCode == 503) { return; }
        throw new InvalidOperationException("Expected disabled service");
    }

    private static byte[] Zip(params (string Name, string Content)[] files)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            foreach (var file in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(file.Name).Open());
                writer.Write(file.Content);
            }
        }
        return output.ToArray();
    }

    private static PluginPackage Example(string? script = null, string version = "1.0.0")
    {
        var manifest = File.ReadAllText(FileIn("study/plugin.json")).Replace("1.0.0", version);
        return PluginPackage.Read(Zip(("plugin.json", manifest), ("main.js", script ?? File.ReadAllText(FileIn("study/main.js")))));
    }

    private static SemesterDto Term() => new()
    {
        Name = "Fall", StartDate = new(2026, 9, 1), EndDate = new(2026, 12, 31),
    };

    public static Task Lifecycle()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        Check(c.Entries.Count() == 6 && c.Entries.All(e => e.Installed && e.Enabled), "defaults");
        int changes = 0;
        c.Changed += () => changes++;
        var stale = new ModuleCatalog(scope.Root);
        c.SetEnabled(ModuleIds.Tablink, false);
        c.SetEnabled(ModuleIds.Tablink, false);
        Reject(() => stale.Remove(ModuleIds.Table), "Changed");
        c.Remove(ModuleIds.Canvas);
        Check(changes == 2, "one event per change");
        var next = new ModuleCatalog(scope.Root);
        Check(!next.Enabled(ModuleIds.Canvas) && !next.Enabled(ModuleIds.Tablink), "restart");
        Check(!next.Entries.Single(x => x.Id == ModuleIds.Canvas).Installed, "removed");
        Check(next.Entries.Single(x => x.Id == ModuleIds.Tablink).Installed, "retained");
        next.Restore(ModuleIds.Canvas);
        next.SetEnabled(ModuleIds.Tablink, true);
        next.Remove(ModuleIds.Hkust);
        next.Remove(ModuleIds.Table);
        Check(!next.Importers.Any(), "all adapters removable");
        next.Restore(ModuleIds.Hkust);
        Check(new ModuleCatalog(scope.Root).Importers.Single().Id == ModuleIds.Hkust, "reinstall");
        return Task.CompletedTask;
    }

    public static Task Corruption()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        var demo = Example();
        c.Install(demo);
        var path = Path.Combine(scope.Root, "packages", demo.Digest + ".schedplugin");
        File.WriteAllText(path, "tampered");
        var current = new ModuleCatalog(scope.Root);
        Check(current.Damaged.Single() == demo.Id && !current.Routes.Any() && current.Enabled(ModuleIds.Table), "isolated damage");
        current.Remove(demo.Id);
        current.Install(demo);
        Check(new ModuleCatalog(scope.Root).Routes.Count() == 2, "repair");
        var registry = Path.Combine(scope.Root, "catalog.json");
        var valid = File.ReadAllText(registry);
        File.Delete(registry);
        Check(new ModuleCatalog(scope.Root).IsReadOnly && !File.Exists(registry), "missing registry never resets sharing");
        File.WriteAllText(registry, valid.Replace("\"enabled\":true,", ""));
        Check(new ModuleCatalog(scope.Root).IsReadOnly, "missing state quarantined");
        File.WriteAllText(registry, "{");
        var locked = new ModuleCatalog(scope.Root);
        Check(locked.IsReadOnly && !locked.Entries.Any(x => x.Enabled), "malformed registry fail closed");
        Reject(() => locked.Restore(ModuleIds.Tablink), "Storage");
        Check(File.ReadAllText(registry) == "{", "no unauthorized reset");
        return Task.CompletedTask;
    }

    public static Task Packages()
    {
        var original = File.ReadAllText(FileIn("school/plugin.json"));
        void Refuse(string text, string code) => Reject(() => PluginPackage.Read(Encoding.UTF8.GetBytes(text)), code);
        Refuse(original.Replace("example.school", ModuleIds.Tablink), "Reserved");
        Refuse(original.Replace("example.school", "../example"), "Manifest");
        Refuse(original.Replace("\"import\"", "\"display\""), "Permissions");
        Refuse(original.Replace("\"apiVersion\": 1", "\"apiVersion\": 2"), "Version");
        Refuse(original.Replace("\"apiVersion\": 1", "\"apiVersion\": 1,\"apiVersion\": 1"), "Manifest");
        Refuse(original.Replace("\"table\"", "\"exe\""), "Format");
        Refuse(original.Replace("\"code\"", "\"unknown\""), "Columns");
        Refuse(original.Replace("\"table\"", "\"table\", \"portal\":\"file:///temp\""), "Manifest");
        Reject(() => PluginPackage.Read(Zip(("plugin.json", original), ("../main.js", ""))), "Archive");
        Reject(() => PluginPackage.Read(Zip(("plugin.json", original), ("plugin.json", original))), "Archive");
        Reject(() => PluginPackage.Read(Zip(("plugin.json", original), ("main.js", "run()"))), "Script");
        Reject(() => PluginPackage.Read(Zip(("plugin.json", new string('x', 102400)))), "Size");
        Reject(() => PluginPackage.Read(new byte[PluginPackage.MaxBytes + 1]), "Size");
        return Task.CompletedTask;
    }

    public static async Task Preferences()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        IPluginSource file = new LocalPluginSource(FileIn("school/plugin.json"));
        c.Install(await file.ReadAsync());
        var pkg = Example();
        c.Install(pkg);
        Check(c.Routes.Select(r => r.Tag).SequenceEqual(["plugin/example.study/planner", "plugin/example.study/guide"]), "routing");
        var settings = c.GetSettings(pkg);
        settings["campus"] = "West ";
        c.SaveSettings(pkg, settings);
        settings["length"] = "20";
        Reject(() => c.SaveSettings(pkg, settings), "Input");
        Reject(() => c.Install(pkg), "Older");
        c.SetEnabled(pkg.Id, false);
        var next = Example(version: "1.2.0");
        c.Install(next);
        Check(!c.Routes.Any() && !c.IsCurrent(pkg), "disabled updates");
        Reject(() => c.Install(pkg), "Older");
        c.SetEnabled(pkg.Id, true);
        Check(c.GetSettings(next)["campus"] == "West ", "preferences survived");
        c.Remove(pkg.Id);
        Check(!File.Exists(Path.Combine(scope.Root, "packages", next.Digest + ".schedplugin")), "uninstalled blob");
        var restart = new ModuleCatalog(scope.Root);
        restart.Install(next);
        Check(restart.GetSettings(next)["campus"] == "West " && restart.Importers.Count() == 4, "reinstall");
    }

    private static Task<PluginResult> Run(ModuleCatalog c, CancellationToken ct = default) =>
        new PluginRuntime(c).RunPageAsync(c.Routes.First(),
            new Dictionary<string, string> { ["focus"] = "练习", ["minutes"] = "120" }, true, ct);

    public static async Task Script()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        c.Install(Example());
        var result = await Run(c);
        Check(result.Text == "练习" && result.Rows.Select(r => r.Value).SequenceEqual(["4", "100", "5"]), "action");
        c.Install(Example("function run(i) { return {text:[typeof System,typeof importNamespace,typeof require,typeof process,typeof fetch,typeof console,typeof http,typeof __send].join(',')}; }", "1.1.0"));
        Check((await Run(c)).Text == string.Join(',', Enumerable.Repeat("undefined", 8)), "no host objects");
    }

    public static async Task Online()
    {
        var manifest = File.ReadAllText(FileIn("online/plugin.json"));
        var source = File.ReadAllText(FileIn("online/main.js"));
        PluginPackage Make(string json, string? script = null) =>
            PluginPackage.Read(Zip(("plugin.json", json), ("main.js", script ?? source)));
        var sample = Make(manifest);
        Check(sample.Manifest.NetworkHosts.SequenceEqual(["raw.githubusercontent.com"]), "explicit network grant");
        foreach (var host in new[] { "localhost", "127.0.0.1", "0x7f.0.0.1", "*.example.org", "example.org:443",
            "private.local", "dev.internal", "bad.example/", "example.org.", "a@b.net", "a.b" })
            Reject(() => Make(manifest.Replace("raw.githubusercontent.com", host)), "Permissions");
        Reject(() => Make(manifest.Replace("\"javascript\", \"network\"", "\"javascript\"")), "Permissions");
        Reject(() => Make(manifest.Replace("[\"raw.githubusercontent.com\"]", "[]")), "Format");
        Reject(() => Make(manifest.Replace("[\"raw.githubusercontent.com\"]", "[\"a.co\",\"a.co\"]")), "Permissions");
        using var scope = new Scope();
        var c = scope.Catalog;
        var pkg = Make(manifest, """
            function run(input) {
                if (typeof http.request !== "function" || typeof __send !== "undefined") throw Error();
                if (input.kind === "page") return { text: http.request({url:"https://unlisted.invalid/"}).body };
                if (input.format !== "network" || input.text !== "" || input.rows.length) throw Error();
                return [{ code:"CS101", title:"Online", days:"Tue", start:"08:30", end:"09:50" }];
            }
            """);
        c.Install(pkg);
        var result = await LocalPreview(c, pkg, CourseDocument.Online());
        Check(result.Courses.Single().Slots.Count == 1, "online draft without file or clipboard");
        try
        {
            await new PluginRuntime(c).RunPageAsync(c.Routes.Single(), new Dictionary<string,string>(), false);
            throw new Exception("Unlisted host reached");
        }
        catch (PluginException e) when (e.Code == "NetworkDenied") { }
    }

    private sealed class ResponseStub(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(handle(request));
    }

    public static async Task HttpPolicy()
    {
        foreach (var blocked in new[] { "127.0.0.1", "10.0.0.1", "172.31.0.1", "192.168.1.1", "169.254.169.254",
            "100.64.0.1", "198.18.0.1", "::1", "fe80::1", "fc00::1", "2002::1", "::ffff:10.0.0.1", "64:ff9b::1" })
            Check(!PluginHttp.Public(IPAddress.Parse(blocked)), "nonpublic address " + blocked);
        Check(PluginHttp.Public(IPAddress.Parse("1.1.1.1")) && PluginHttp.Public(IPAddress.Parse("2606:4700:4700::1111")), "public DNS");
        const string url = "https://api.example.org/schedule";
        static async Task Deny(object options, string reason = "NetworkDenied")
        {
            using var http = new PluginHttp(["api.example.org"], new ResponseStub(_ => throw new Exception("sent request")));
            try { await http.SendAsync(JsonSerializer.Serialize(options)); throw new Exception("Expected request rejection"); }
            catch (PluginException e) when (e.Code == reason) { }
        }
        foreach (string target in new[] { "http://api.example.org", "https://api.example.org:9443", "https://api.example.org.evil.test",
            "https://api.example.org@evil.test", "https://name@api.example.org", "https://127.0.0.1", "file:///test", "https://sub.api.example.org" })
            await Deny(new { url = target });
        await Deny(new { url, method = "PUT" });
        await Deny(new { url, headers = new { Host = "another.example" } });
        await Deny(new { url, headers = new { Accept = "text/plain\r\nBad: test" } });
        await Deny(new { url, method = "POST", body = new string('x', 262145) }, "NetworkLimit");
        int sent = 0;
        using var client = new PluginHttp(["api.example.org"], new ResponseStub(request =>
        {
            sent++;
            if (sent == 1)
            {
                Check(request.Method == HttpMethod.Post && request.Content!.ReadAsStringAsync().Result == "测试"
                    && request.Content.Headers.ContentType!.MediaType == "application/json", "POST content");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("响应") };
            }
            if (sent == 2)
                return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://other.example/") } };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1048577]) };
        }));
        var response = await client.SendAsync(JsonSerializer.Serialize(new { url, method = "POST", body = "测试",
            headers = new Dictionary<string,string> { ["Content-Type"] = "application/json" } }));
        using var parsed = JsonDocument.Parse(response);
        Check(parsed.RootElement.GetProperty("ok").GetBoolean() && parsed.RootElement.GetProperty("body").GetString() == "响应", "UTF-8 response");
        var get = JsonSerializer.Serialize(new { url });
        Check((await client.SendAsync(get)).Contains("\"status\":302") && sent == 2, "no second request on redirect");
        for (int i = 0; i < 3; i++)
        {
            try { await client.SendAsync(get); throw new Exception("Expected network limit"); }
            catch (PluginException e) when (e.Code == "NetworkLimit") { }
        }
        Check(sent == 4, "call count limit");
    }

    public static async Task WebLogin()
    {
        var manifest = File.ReadAllText(FileIn("weblogin/plugin.json"));
        PluginPackage Make(string json, string? script = null) => PluginPackage.Read(Zip(
            ("plugin.json", json), ("main.js", script ?? File.ReadAllText(FileIn("weblogin/main.js")))));
        var pkg = Make(manifest);
        Check(pkg.Manifest.AllowsLoginNavigation("https://sso.campus.example/verify?next=a"), "SSO redirect");
        foreach (string link in new[] { "http://portal.campus.example", "https://sso.campus.example.bad.example/",
            "https://a@sso.campus.example", "https://other.example", "https://sso.campus.example:9443", "file:///tmp" })
            Check(!pkg.Manifest.AllowsLoginNavigation(link), "blocked navigation");
        Reject(() => Make(manifest.Replace(", \"webLogin\"", "")), "Permissions");
        Reject(() => Make(manifest.Replace("https://portal.campus.example", "https://other.example")), "Permissions");
        Reject(() => Make(manifest.Replace("[\"portal.campus.example\"]", "[\"other.example\"]")), "Permissions");
        using var scope = new Scope();
        var c = scope.Catalog;
        c.Install(pkg);
        try { await LocalPreview(c, pkg, CourseDocument.Online()); throw new Exception("required session"); }
        catch (PluginException ex) when (ex.Code == "LoginRequired") { }
        var isolated = new Cookie("only_sso", "private", "/", "sso.campus.example");
        Reject(() => c.StartSession(pkg, [isolated]), "NoSession");
        var expired = new Cookie("old", "sample", "/", "portal.campus.example") { Expired = true };
        Reject(() => c.StartSession(pkg, [expired]), "NoSession");
        var cookie = new Cookie("course", "sample", "/api", ".campus.example") { Secure = true, HttpOnly = true };
        c.StartSession(pkg, [cookie, isolated]);
        var session = c.CurrentSession(pkg)!;
        Check(!new ModuleCatalog(scope.Root).HasSession(pkg), "no session persisted");
        int calls = 0;
        using var http = new PluginHttp(pkg.Manifest.NetworkHosts, new ResponseStub(request =>
        {
            calls++;
            string value = request.Headers.TryGetValues("Cookie", out var cookies) ? cookies.Single() : "";
            Check(value == (calls switch { 1 => "course=sample", 2 => "course=renewed", _ => "" }), "cookie scope and rotation");
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("classes") };
            response.Headers.Add("Set-Cookie", "course=renewed; Path=/api; Secure; HttpOnly");
            return response;
        }));
        const string query = """{"url":"https://portal.campus.example/api/timetable"}""";
        string answer = await http.SendAsync(query, session);
        Check(!answer.Contains("renewed") && !answer.Contains("sample"), "no cookie headers in script result");
        await http.SendAsync(query, session);
        await http.SendAsync(query);
        await http.SendAsync(query.Replace("/api/", "/public/"), session);
        c.SetEnabled(pkg.Id, false);
        Check(!c.HasSession(pkg) && session.Revoked.IsCancellationRequested, "disable revokes");
        c.SetEnabled(pkg.Id, true);
        c.StartSession(pkg, [cookie]);
        var next = Make(manifest.Replace("1.0.0", "1.0.1"), """
            function run() {
                if (typeof session.request!=="function" || !session.logout()) throw Error();
                return [{code:"CS102",title:"Demo",days:"Mon",start:"10:00",end:"11:00"}];
            }
            """);
        c.Install(next);
        Check(!c.HasSession(pkg) && !c.HasSession(next), "updated package needs fresh session");
        c.StartSession(next, [cookie]);
        await LocalPreview(c, next, CourseDocument.Online());
        Check(!c.HasSession(next), "script logout");
        c.StartSession(next, [cookie]);
        c.Remove(next.Id);
        Check(!c.HasSession(next), "uninstall revokes");
    }

    public static async Task StalePlugin()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        var pkg = Example();
        c.Install(pkg);
        var other = new ModuleCatalog(scope.Root);
        other.SetEnabled(pkg.Id, false);
        try { await Run(c); throw new Exception("Ran a stale module"); }
        catch (PluginException e) when (e.Code == "Changed") { }
        c.Refresh();
        Check(!c.Routes.Any(), "hidden after refresh");
        c.SetEnabled(pkg.Id, true);
        c.SaveSettings(pkg, c.GetSettings(pkg));
        var path = Path.Combine(scope.Root, "settings", "plugin-" + pkg.Id + ".json");
        File.WriteAllText(path, "{");
        Reject(() => c.GetSettings(pkg), "Settings");
        try { await Run(c); throw new Exception("Ignored damaged settings"); }
        catch (PluginException e) when (e.Code == "Settings") { }
        Check(File.ReadAllText(path) == "{", "no implicit reset");
        var defaults = pkg.Manifest.Settings.ToDictionary(s => s.Key, s => s.Default);
        c.SaveSettings(pkg, defaults);
        Check((await Run(c)).Rows.Length == 3, "explicit reset");
        File.WriteAllText(Path.Combine(scope.Root, "packages", pkg.Digest + ".schedplugin"), "changed");
        try { await Run(c); throw new Exception("Ran a damaged module"); }
        catch (PluginException e) when (e.Code == "Missing") { }
    }

    public static async Task Failures()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        int generation = 0;
        foreach (string bad in new[] { "while(true){}", "throw new Error('private');", "return {text: 'ok', property: 1};",
            "return {rows:[null]};", "return {text: eval('1')};", "return {text:'x'.repeat(20000)};" })
        {
            c.Install(Example("function run(){ " + bad + " }", "1.0." + generation++));
            try { await Run(c).WaitAsync(TimeSpan.FromSeconds(9)); }
            catch (PluginException ex) when (ex.Code is "Script" or "Timeout" or "Output") { continue; }
            throw new InvalidOperationException("Expected isolated failure");
        }
        c.Install(Example(version: "2.0.0"));
        try { await Run(c, new CancellationToken(true)); throw new Exception("cancellation"); }
        catch (OperationCanceledException) { }
        Check((await Run(c)).Rows.Length == 3, "recovery");
    }

    private static Task<SisParsePreviewDto> LocalPreview(ModuleCatalog c, PluginPackage pkg, CourseDocument doc) =>
        new CourseImport(c).PreviewAsync(pkg, Term(), doc, (_, _, _) => throw new Exception("Unexpected network path"));

    public static async Task Tables()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        var adapter = await new LocalPluginSource(FileIn("school/plugin.json")).ReadAsync();
        c.Install(adapter);
        var doc = await CourseDocument.ReadFileAsync(FileIn("school/example.csv"), "table");
        var preview = await LocalPreview(c, adapter, doc);
        var cs = preview.Courses.First();
        Check(cs.Code == "CS101" && cs.Slots.Count == 2 && preview.Courses.Count == 2, "course grouping");
        Check(cs.Slots[0].Weekdays.SequenceEqual([RustWeekday.Mon, RustWeekday.Wed]) &&
            cs.Slots[1].Component == CourseComponentValue.Lab && cs.Slots[1].WeekParity == WeekParity.Odd, "session mapping");
        Check(cs.Slots[0].StartDate == null && cs.Slots[0].EndDate == null && cs.Slots[0].WeekRange == new WeekRangeTuple(1, 12), "term inheritance");
        var table = c.Importers.Single(m => m.Id == ModuleIds.Table).Package;
        var input = "课程代码\t课程名称\t星期\t开始时间\t结束时间\t周次\nX\t统计\t周三、周五\t23:00\t0:30\t2-4,6";
        var slot = (await LocalPreview(c, table, CourseDocument.FromText(input, "table"))).Courses.Single().Slots.Single();
        Check(slot.StartTime == new TimeOnly(23, 0) && slot.EndTime == new TimeOnly(0, 30) &&
            slot.ExplicitWeeks!.SequenceEqual([2, 3, 4, 6]), "TSV and overnight");
        foreach (var (before, after, expected) in new[]
        {
            ("0:30", "23:00", "Time"), ("2-4,6", "1-98", "Week"), ("周三、周五", "X", "Day"),
            ("课程代码", "错误列名", "Columns"), ("0:30", "25:00", "Time"),
        })
        {
            try { await LocalPreview(c, table, CourseDocument.FromText(input.Replace(before, after), "table")); }
            catch (PluginException ex) when (ex.Code == expected) { continue; }
            throw new Exception("Bad table accepted");
        }
    }

    public static async Task Workbook()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        var table = c.Importers.Single(m => m.Id == ModuleIds.Table).Package;
        string sheet = """
            <worksheet><sheetData>
              <row><c t="inlineStr"><is><t>code</t></is></c><c t="inlineStr"><is><t>title</t></is></c>
                <c t="inlineStr"><is><t>days</t></is></c><c t="inlineStr"><is><t>start</t></is></c>
                <c t="inlineStr"><is><t>end</t></is></c></row>
              <row><c r="A2" t="s"><v>0</v></c><c r="B2" t="s"><v>1</v></c><c r="C2"><v>1</v></c>
                <c r="D2"><v>0.375</v></c><c r="E2"><v>0.4375</v></c></row>
            </sheetData></worksheet>
            """;
        var input = Path.Combine(scope.Root, "courses.xlsx");
        File.WriteAllBytes(input, Zip(
            ("xl/workbook.xml", "<workbook xmlns:r='r'><sheets><sheet r:id='rId2'/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", "<Relationships><Relationship Id='rId2' Target='worksheets/sheet2.xml'/></Relationships>"),
            ("xl/sharedStrings.xml", "<sst><si><t>EN</t></si><si><t>English</t></si></sst>"),
            ("xl/worksheets/sheet2.xml", sheet)));
        var preview = await LocalPreview(c, table, await CourseDocument.ReadFileAsync(input, "table"));
        var result = preview.Courses.Single();
        Check(result.Code == "EN" && result.Title == "English" && result.Slots[0].StartTime == new TimeOnly(9, 0)
            && result.Slots[0].EndTime == new TimeOnly(10, 30), "Excel times");
    }

    public static async Task WorkbookDates()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        var table = c.Importers.Single(m => m.Id == ModuleIds.Table).Package;
        var term = Term();
        var file = Path.Combine(scope.Root, "mac.xlsx");
        int serial = term.StartDate.DayNumber - new DateOnly(1904, 1, 1).DayNumber;
        static string Cell(string value) => $"<c t='inlineStr'><is><t>{value}</t></is></c>";
        var titles = string.Concat(new[] { "code", "title", "days", "start", "end", "from" }.Select(Cell));
        var fields = string.Concat(new[] { "C2", "计算机", "周二", "08:30", "10:00" }.Select(Cell));
        File.WriteAllBytes(file, Zip(
            ("xl/workbook.xml", "<workbook xmlns:r='r'><workbookPr date1904='1'/><sheets><sheet r:id='a'/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", "<Relationships><Relationship Id='a' Target='/xl/worksheets/s.xml'/></Relationships>"),
            ("xl/worksheets/s.xml", $"<worksheet><row>{titles}</row><row>{fields}<c><v>{serial}</v></c></row></worksheet>")));
        var preview = await LocalPreview(c, table, await CourseDocument.ReadFileAsync(file, "table"));
        Check(preview.Courses.Single().Slots.Single().StartDate == term.StartDate, "1904 epoch");
        var source = "\n\ncode;title;days;start;end\nC1;\"课程,导论\";Tue;09:00;10:30";
        var semicolon = await LocalPreview(c, table, CourseDocument.FromText(source, "table"));
        Check(semicolon.Courses.Single().Title == "课程,导论", "leading blank lines and semicolon");
        string large = new string('x', 1024 * 1024 + 1);
        Check(CourseDocument.FromText(large, "hkust").Text == large, "keep original HKUST clipboard capacity");
        Reject(() => CourseDocument.FromText(large, "text"), "Size");
    }

    public static async Task Import()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        var pkg = Example();
        c.Install(pkg);
        c.SetEnabled(ModuleIds.Hkust, false);
        var opts = c.GetSettings(pkg);
        opts["campus"] = "North ";
        c.SaveSettings(pkg, opts);
        await using var daemon = new DaemonProcessManager();
        var ready = await daemon.StartAsync(scope.Db, enableMdns: false, managedModules: true);
        using var api = new DaemonApiClient(daemon.BaseUrl, ready.BearerToken);
        var term = await api.CreateSemesterAsync(Term());
        var doc = await CourseDocument.ReadFileAsync(FileIn("study/example.json"), "text");
        var preview = await new CourseImport(c).PreviewAsync(pkg, term, doc, api.PreviewSisAsync);
        var slot = preview.Courses.Single().Slots.First();
        Check(slot.StartTime == new TimeOnly(8, 30) && slot.Location == "North E1-204", "script result");
        Check((await api.ListCoursesAsync()).Count == 0, "preview must not commit");
        var request = new SisImportRequestDto { PreviewOverride = preview, SemesterId = term.Id,
            ExpectedModuleDigest = pkg.Digest, ExpectedSemesterRev = term.Rev };
        c.SetEnabled(pkg.Id, false);
        await Unavailable(() => api.ImportSisAsync(request));
        c.SetEnabled(pkg.Id, true);
        var committed = await api.ImportSisAsync(request);
        Check(committed.Single().Slots.Count == 2 && (await api.ListCoursesAsync()).Count == 1, "confirmed");
        request.ReplaceExisting = true;
        request.ExpectedCourseRevisions = committed.ToDictionary(c => c.Id, c => c.Rev);
        request.ExpectedModuleDigest = new string('a', 64);
        await Unavailable(() => api.ImportSisAsync(request));
        request.ExpectedModuleDigest = pkg.Digest;
        async Task RejectStale()
        {
            try { await api.ImportSisAsync(request); }
            catch (DaemonApiException e) when (e.StatusCode == 409) { return; }
            throw new InvalidOperationException("A stale preview replaced existing courses");
        }
        request.ExpectedSemesterRev = term.Rev + 1;
        await RejectStale();
        request.ExpectedSemesterRev = term.Rev;
        request.ExpectedCourseRevisions = [];
        await RejectStale();
        var original = committed.Single();
        Check((await api.ListCoursesAsync()).Single().Id == original.Id, "stale replace did not tombstone");
        request.ExpectedCourseRevisions = new() { [original.Id] = original.Rev + 1 };
        await RejectStale();
        request.ExpectedCourseRevisions[original.Id] = original.Rev;
        var replacement = await api.ImportSisAsync(request);
        Check(replacement.Single().Id != original.Id, "reviewed replacement");
        c.Remove(pkg.Id);
        Check((await api.ListCoursesAsync()).Single().Code == "CS101", "kept classes");
        await Unavailable(() => api.ImportSisAsync(request));
    }

    public static async Task Services()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        await using var daemon = new DaemonProcessManager();
        var ready = await daemon.StartAsync(scope.Db, enableMdns: false, managedModules: true);
        using var api = new DaemonApiClient(daemon.BaseUrl, ready.BearerToken);
        var term = await api.CreateSemesterAsync(Term());
        c.SetEnabled(ModuleIds.Mail, false);
        c.SetEnabled(ModuleIds.Canvas, false);
        c.SetEnabled(ModuleIds.Hkust, false);
        await Unavailable(() => api.GetProviderConfigAsync());
        await Unavailable(() => api.ListMailAccountsAsync());
        await Unavailable(() => api.SyncCanvasIcsAsync(""));
        await Unavailable(() => api.PreviewSisAsync(term.Id, ""));
        await api.ListCanvasDeadlinesAsync();
        await api.GetSystemLogsAsync();
        Check((await api.GetDesktopSnapshotAsync()).Semesters.Single().Id == term.Id, "core still works");
        c.SetEnabled(ModuleIds.Mail, true);
        await api.ListMailAccountsAsync();
        c.SetEnabled(ModuleIds.Hkust, true);
        var path = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "sis"), "*.html").First();
        var sis = await new CourseImport(c).PreviewAsync(c.Importers.First(m => m.Id == ModuleIds.Hkust).Package,
            term, CourseDocument.FromText(await File.ReadAllTextAsync(path), "hkust"), api.PreviewSisAsync);
        Check(sis.ParserId == "hkust-peoplesoft-html", "preserve original parser");
    }

    public static async Task Tablink()
    {
        using var scope = new Scope();
        var c = scope.Catalog;
        await using var daemon = new DaemonProcessManager();
        var ready = await daemon.StartAsync(scope.Db, enableMdns: false, managedModules: true);
        using var api = new DaemonApiClient(daemon.BaseUrl, ready.BearerToken);
        Check(ready.ModuleApi == 1, "managed daemon acknowledgment");
        var lanPort = new Uri("https://" + ready.LanAddr).Port;
        using var http = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert != null && string.Equals(cert.GetCertHashString(HashAlgorithmName.SHA256),
                    ready.CertFingerprintSha256, StringComparison.OrdinalIgnoreCase),
        }) { BaseAddress = new Uri($"https://127.0.0.1:{lanPort}/lan/v1/"), Timeout = TimeSpan.FromSeconds(10) };

        async Task<string> Pair(string code, string id, string? role, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var resp = await http.PostAsJsonAsync("pair", new
            { pairing_code = code, device_id = id, device_name = "Test", expected_role = role });
            Check(resp.StatusCode == expected, "role-aware pairing " + resp.StatusCode);
            if (expected != HttpStatusCode.OK) return "";
            var result = await resp.Content.ReadFromJsonAsync<JsonElement>();
            return result.GetProperty("device_token").GetString()!;
        }
        async Task<string> Get(string path, string token, HttpStatusCode code, bool sync = false)
        {
            using var req = new HttpRequestMessage(sync ? HttpMethod.Post : HttpMethod.Get, path);
            req.Headers.Authorization = new("Bearer", token);
            if (sync) req.Content = JsonContent.Create(new { device_id = "test-phone", since_cursor = 0, ops = Array.Empty<object>() });
            using var result = await http.SendAsync(req);
            Check(result.StatusCode == code, path + " returned " + result.StatusCode);
            return await result.Content.ReadAsStringAsync();
        }
        const string path = "display/agenda?tzid=Asia%2FShanghai&max_bytes=2048";
        var first = await api.CreatePairingTicketAsync(true);
        var token = await Pair(first.PairingCode6Digit, "test-display", "display");
        var before = await Get(path, token, HttpStatusCode.OK);
        var pending = await api.CreatePairingTicketAsync(true);
        c.SetEnabled(ModuleIds.Tablink, false);
        await Unavailable(() => api.CreatePairingTicketAsync(true));
        await Get(path, token, HttpStatusCode.ServiceUnavailable);
        await Get("ping", token, HttpStatusCode.ServiceUnavailable);
        await Pair(pending.PairingCode6Digit, "test-second", "display", HttpStatusCode.ServiceUnavailable);
        await Pair(pending.PairingCode6Digit, "test-second", null, HttpStatusCode.Conflict);
        var phone = await Pair((await api.CreatePairingTicketAsync(false)).PairingCode6Digit, "test-phone", "sync");
        await Get("ping", phone, HttpStatusCode.OK);
        await Get("sync", phone, HttpStatusCode.OK, true);
        c.Remove(ModuleIds.Tablink);
        await Get(path, token, HttpStatusCode.ServiceUnavailable);
        Check((await api.ListPairedDevicesAsync()).Count == 2, "preserve paired devices");
        c.Restore(ModuleIds.Tablink);
        var after = await Get(path, token, HttpStatusCode.OK);
        Check(before.Contains("windows") && after.Contains("windows"), "schedule response restored");
        await Get("ping", token, HttpStatusCode.OK);
        await Get("sync", phone, HttpStatusCode.OK, true);
        await Get("sync", token, HttpStatusCode.Forbidden, true);
        var registry = Path.Combine(scope.Root, "catalog.json");
        var valid = File.ReadAllText(registry);
        var tablink = c.Entries.Single(m => m.Id == ModuleIds.Tablink).Package;
        var canvas = c.Entries.Single(m => m.Id == ModuleIds.Canvas).Package;
        foreach (string corrupt in new[] { valid.Replace(canvas.Digest, "x"), valid.Replace(tablink.Digest, canvas.Digest),
            valid.Replace(ModuleIds.Mail, "bad id"), valid + new string(' ', 33 * 1024), valid.Replace(ModuleIds.Mail, ModuleIds.Tablink) })
        {
            File.WriteAllText(registry, corrupt);
            await Get(path, token, HttpStatusCode.ServiceUnavailable);
            await Get("ping", phone, HttpStatusCode.OK);
        }
        File.WriteAllText(registry, "{");
        await Get(path, token, HttpStatusCode.ServiceUnavailable);
        await Get("ping", phone, HttpStatusCode.OK);
    }
}
