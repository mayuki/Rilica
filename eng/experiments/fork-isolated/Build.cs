using Rilica.Compiler;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;

static class Build
{
    public static void Compile(string sysroot, string root, string source, string output)
    {
        string Lib(string file) => Path.Combine(sysroot, "lib", file);
        var app = ModuleLoader.Load(source);
        var main = app.Functions.Single(f => f.Name == "main");
        if (main.Arguments.Length is not (0 or 2) || main.FunctionType.Return is not IntType { Bits: 32 })
            throw new NotSupportedException("Expected int main(void) or int main(int, char **).");
        main.Name = "poc_app";
        int workers = Environment.GetEnvironmentVariable("FORKLAB_PASS") == "none" ? 0 : new ForkPass(app).Run(main);

        var link = new LinkOptions { AddressModel = AddressModel.Isolated };
        if (Environment.GetEnvironmentVariable("FORKLAB_PG") is "1" or "roots") link.DefaultStackSize = 8 << 20;
        link.Exports.AddRange(["_start_c", "poc_app", "exit", "poc_set_replay", "poc_thread_start"]);
        if (Environment.GetEnvironmentVariable("FORKLAB_PG") == "roots")
            link.Exports.AddRange(["poc_aux", "poc_conn"]);
        if (Environment.GetEnvironmentVariable("FORKLAB_VALKEY") == "1")
        {
            link.Exports.Add("poc_rdb");
            link.DefaultStackSize = 4 << 20;
        }
        for (int i = 0; i < workers; ++i) link.Exports.Add($"poc_worker_{i}");
        link.Exports.Add("poc_request");
        var linker = new Linker(link);
        linker.Add(app);
        linker.Add(ModuleLoader.Load(Path.Combine(Path.GetDirectoryName(root)!, "pthread.o")));
        linker.Add(ModuleLoader.Load(root));
        linker.Add(ModuleLoader.Load(Lib("crt1.o")));
        void AddArchive(string path)
        {
            var members = Archive.Read(path);
            var objects = new Module[members.Count];
            Parallel.For(0, members.Count, i => objects[i] = ModuleLoader.Load(
                members[i].Data.Span, $"{path}({members[i].Name})"));
            linker.AddArchive(objects);
        }
        if (Environment.GetEnvironmentVariable("FORKLAB_INPUTS") is string list)
        {
            foreach (string path in File.ReadLines(list))
            {
                if (path.EndsWith(".a")) AddArchive(path);
                else linker.Add(ModuleLoader.Load(path));
            }
        }
        AddArchive(Lib("libc.a"));
        var program = linker.Link();
        var options = new CompilerOptions
        {
            AssemblyName = Path.GetFileNameWithoutExtension(output),
            Namespace = "Guest",
            Atomics = true,
            StateMode = StateMode.Instance
        };
        options.ImportBindings["env"] = new ImportBinding("ForkLab", "Bridge");
        string location = typeof(Bridge).Assembly.Location;
        options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(location), location));
        using var file = File.Create(output);
        Compiler.Compile(program, options, file);
    }
}
