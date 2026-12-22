using System.CommandLine;
using Rilica.Cli;

var root = new RootCommand("Rilica: LLVM IR to CIL");

var inspectInputs = new Argument<string[]>("inputs") { Description = "Bitcode files, IR as text, or archives of them", Arity = ArgumentArity.OneOrMore };
var inspect = new Command("inspect", "Count what the IR of a program is made of") { inspectInputs };
inspect.SetAction(result => InspectCommand.Run(result.GetRequiredValue(inspectInputs), Console.Out));
root.Add(inspect);

return root.Parse(args).Invoke();
