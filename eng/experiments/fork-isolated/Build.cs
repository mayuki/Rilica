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
        var link = new LinkOptions { AddressModel = AddressModel.Isolated };
        if (int.TryParse(Environment.GetEnvironmentVariable("FORKLAB_STACK_MIB"), out int stack))
            link.DefaultStackSize = checked(stack * 1024 * 1024);
        link.Exports.AddRange(["_start_c", "poc_app", "exit", "poc_set_replay", "poc_thread_start"]);
        link.Exports.Add("poc_request");
        var applications = new HashSet<Module> { app };
        var inputs = new List<Module>
        {
            app, ModuleLoader.Load(Path.Combine(Path.GetDirectoryName(root)!, "pthread.o")),
            ModuleLoader.Load(root), ModuleLoader.Load(Lib("crt1.o"))
        };
        var archives = new List<Module[]>();
        Module[] ReadArchive(string path)
        {
            var members = Archive.Read(path);
            var objects = new Module[members.Count];
            Parallel.For(0, members.Count, i => objects[i] = ModuleLoader.Load(
                members[i].Data.Span, $"{path}({members[i].Name})"));
            archives.Add(objects);
            return objects;
        }
        if (Environment.GetEnvironmentVariable("FORKLAB_INPUTS") is string list)
        {
            foreach (string path in File.ReadLines(list))
            {
                if (path.EndsWith(".a")) applications.UnionWith(ReadArchive(path));
                else
                {
                    var obj = ModuleLoader.Load(path);
                    inputs.Add(obj);
                    applications.Add(obj);
                }
            }
        }
        ReadArchive(Lib("libc.a"));
        LinkedProgram Link()
        {
            var linker = new Linker(link);
            foreach (var input in inputs) linker.Add(input);
            foreach (var archive in archives) linker.AddArchive(archive);
            return linker.Link();
        }

        // Let the real linker choose archive members and resolve weak symbols.
        // The pass adds imports and exports, so discard the first layout.
        string? mode = Environment.GetEnvironmentVariable("FORKLAB_PASS");
        Module[] selected = [app];
        if (mode == "hybrid" && applications.Count > 1)
        {
            selected = Link().Modules.Where(applications.Contains).ToArray();
            Console.Error.WriteLine($"selected={selected.Length}/{applications.Count} application modules");
        }
        var pass = new ForkPass(app);
        int workers = mode == "none" ? 0 : pass.Run(main, selected);
        link.Exports.AddRange(pass.ReplayEntries);
        for (int i = 0; i < workers; ++i) link.Exports.Add($"poc_worker_{i}");
        var program = Link();
        if (mode == "hybrid" && !program.Modules.Where(applications.Contains).SequenceEqual(selected))
            throw new InvalidDataException("Application member selection changed after fork transformation");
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
