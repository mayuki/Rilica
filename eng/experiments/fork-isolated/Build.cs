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
        var pass = new ForkPass(app);
        int workers = Environment.GetEnvironmentVariable("FORKLAB_PASS") == "none" ? 0 : pass.Run(main);

        var link = new LinkOptions { AddressModel = AddressModel.Isolated };
        if (int.TryParse(Environment.GetEnvironmentVariable("FORKLAB_STACK_MIB"), out int stack))
            link.DefaultStackSize = checked(stack * 1024 * 1024);
        link.Exports.AddRange(["_start_c", "poc_app", "exit", "poc_set_replay", "poc_thread_start"]);
        for (int i = 0; i < pass.AutoCount; ++i) link.Exports.Add($"poc_auto_{i}");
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
