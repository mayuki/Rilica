using System.Globalization;
using System.Text;
using System.Text.Json;
using Rilica.AArch64.Encodings;

// Writes the table of A64 encodings as C#: see eng/aarch64/encodings.sh, which runs this
if (args is not [string description, string omitted, string notices, string output])
{
    Console.Error.WriteLine("usage: Encodings INSTRUCTIONS.JSON OMITTED.TXT THIRD-PARTY-NOTICES.MD OUTPUT.CS");
    return 2;
}

try
{
    using var document = JsonDocument.Parse(File.ReadAllBytes(description), new JsonDocumentOptions { MaxDepth = 256 });
    var encodings = Description.Read(document.RootElement);
    Omitted.Apply(File.ReadAllLines(omitted), encodings);
    Overlaps.Check(encodings);
    File.WriteAllText(output, new TableWriter(encodings, File.ReadAllText(notices)).Write(), new UTF8Encoding(false));
    Console.WriteLine($"{encodings.Count} encodings are in {output}");
    return 0;
}
catch (FormatException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

namespace Rilica.AArch64.Encodings
{
    /// <summary>Bits of an instruction that are looked at (<paramref name="Mask"/>) and what they are to be.</summary>
    internal readonly record struct Pattern(uint Mask, uint Value)
    {
        public bool Contradicts(Pattern other) => ((Value ^ other.Value) & Mask & other.Mask) != 0;

        /// <summary>The pattern of the words that are of both.</summary>
        public Pattern And(Pattern other) => new(Mask | other.Mask, Value | other.Value);

        /// <summary>What this says beyond the other.</summary>
        public Pattern Without(Pattern other) => new(Mask & ~other.Mask, Value & ~other.Mask);

        /// <summary>The pattern of a field: a character for each bit, the highest first, where x is either.</summary>
        public static Pattern Of(string bits, int start)
        {
            uint mask = 0, value = 0;
            for (int i = 0; i < bits.Length; i++)
            {
                uint bit = 1u << (start + bits.Length - 1 - i);
                switch (bits[i])
                {
                    case 'x':
                        break;
                    case '0':
                        mask |= bit;
                        break;
                    case '1':
                        mask |= bit;
                        value |= bit;
                        break;
                    default:
                        throw new FormatException($"'{bits}' is not a pattern of bits");
                }
            }

            return new Pattern(mask, value);
        }
    }

    /// <summary>A field of an encoding, by the name that Arm gives it.</summary>
    internal sealed record Field(string Name, int Start, int Width);

    /// <summary>
    /// Features of which a processor needs some: any of the alternatives, each of which is all the features in it. One
    /// alternative without features is what every processor has.
    /// </summary>
    internal sealed class Requirement
    {
        public static readonly Requirement None = new([[]]);

        private Requirement(IEnumerable<IEnumerable<string>> alternatives)
        {
            var sets = alternatives.Select(static a => new SortedSet<string>(a, StringComparer.Ordinal)).ToList();

            // (an alternative that asks for more than another one does adds nothing)
            Alternatives =
            [
                .. sets.Where((set, i) => !sets.Where((other, j) => i != j && other.IsSubsetOf(set) && (other.Count < set.Count || j < i)).Any())
                    .Select(static set => set.ToArray()),
            ];
        }

        public string[][] Alternatives { get; }

        public static Requirement Of(string feature) => new([[feature]]);

        public Requirement And(Requirement other) =>
            new(Alternatives.SelectMany(_ => other.Alternatives, static (a, b) => a.Concat(b)));

        public Requirement Or(Requirement other) => new(Alternatives.Concat(other.Alternatives));

        public override string ToString() => string.Join(" | ", Alternatives.Select(static a => string.Join(" & ", a)));
    }

    internal sealed class Encoding(string name, string[] groups)
    {
        public string Name => name;

        /// <summary>The groups the encoding is in, the outermost first.</summary>
        public string[] Groups => groups;

        public string Mnemonic => name[..name.IndexOf('_', StringComparison.Ordinal)];

        /// <summary>True for SVE and SME, whose fields nothing reads: the processor that Rilica presents has neither.</summary>
        public bool IsScalable => groups[0] is "sve" or "sme";

        public Pattern Fixed { get; set; }

        /// <summary>Words that are of the fixed bits and are still not this instruction.</summary>
        public List<Pattern> Excluded { get; } = [];

        public Requirement Requirement { get; set; } = Requirement.None;

        /// <summary>Features that words of a pattern need in addition.</summary>
        public List<(Pattern Pattern, Requirement Requirement)> Additional { get; } = [];

        /// <summary>The named fields, from the lowest bit up.</summary>
        public List<Field> Fields { get; } = [];

        /// <summary>The fields that only a group names, for bits that the instruction itself has as fixed ones without a name.</summary>
        public Dictionary<string, Field> GroupFields { get; } = new(StringComparer.Ordinal);

        public Field FieldNamed(string field) =>
            Fields.Find(f => f.Name == field) ?? GroupFields.GetValueOrDefault(field) ??
            throw new FormatException($"{Name} has no field {field}");

        public void Exclude(Pattern pattern)
        {
            if (!pattern.Contradicts(Fixed) && pattern.Without(Fixed) is var rest && !Excluded.Contains(rest))
            {
                Excluded.Add(rest);
            }
        }
    }

    /// <summary>Reads the encodings of A64 from Arm's description.</summary>
    internal static class Description
    {
        public static List<Encoding> Read(JsonElement root)
        {
            var encodings = new List<Encoding>();
            var set = root.GetProperty("instructions").EnumerateArray().Single(static s => s.GetProperty("name").GetString() == "A64");
            foreach (var child in set.GetProperty("children").EnumerateArray())
            {
                Walk(child, [], encodings);
            }

            return encodings;
        }

        private static void Walk(JsonElement node, List<JsonElement> parents, List<Encoding> encodings)
        {
            switch (node.GetProperty("_type").GetString())
            {
                case "Instruction.InstructionGroup":
                    parents.Add(node);
                    foreach (var child in node.GetProperty("children").EnumerateArray())
                    {
                        Walk(child, parents, encodings);
                    }

                    parents.RemoveAt(parents.Count - 1);
                    break;

                case "Instruction.Instruction":
                    // (its children are the other names it has in assembly)
                    encodings.Add(ReadInstruction(node, parents));
                    break;

                case string other:
                    throw new FormatException($"{other} is not expected among the instructions");
            }
        }

        private static Encoding ReadInstruction(JsonElement node, List<JsonElement> parents)
        {
            var encoding = new Encoding(NameOf(node), [.. parents.Select(NameOf)]);
            foreach (var parent in parents)
            {
                foreach (var (field, _) in ReadBits(parent))
                {
                    if (field.Name.Length > 0)
                    {
                        encoding.GroupFields[field.Name] = field;
                    }
                }
            }

            uint covered = 0;
            foreach (var (field, bits) in ReadBits(node))
            {
                var pattern = Pattern.Of(bits, field.Start);
                encoding.Fixed = encoding.Fixed.And(pattern);
                covered |= Pattern.Of(new string('0', field.Width), field.Start).Mask;
                if (field.Name.Length > 0)
                {
                    encoding.Fields.Add(field);
                }
            }

            if (covered != uint.MaxValue)
            {
                throw new FormatException($"{encoding.Name} does not say what all of its bits are");
            }

            encoding.Fields.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            foreach (var scope in parents.Append(node))
            {
                Restrict(scope.GetProperty("condition"), encoding);
            }

            // A hint of a feature that a processor lacks does nothing: that is what hints are for
            if (encoding.Groups[^1] == "hints")
            {
                encoding.Requirement = Requirement.None;
            }

            return encoding;
        }

        private static string NameOf(JsonElement node) => node.GetProperty("name").GetString()!;

        /// <summary>
        /// The bits of an instruction or a group, with the name of the field they are, if any. (A bit that "should be"
        /// one of the two is fixed for us: assemblers write nothing else, and a processor may take another for no instruction.)
        /// </summary>
        private static IEnumerable<(Field Field, string Bits)> ReadBits(JsonElement node)
        {
            foreach (var value in node.GetProperty("encoding").GetProperty("values").EnumerateArray())
            {
                var range = value.GetProperty("range");
                string bits = Unquote(value.GetProperty("value"));
                int width = range.GetProperty("width").GetInt32();
                if (bits.Length != width)
                {
                    throw new FormatException($"{NameOf(node)} has a field of {width} bits that are '{bits}'");
                }

                string name = value.GetProperty("_type").GetString() == "Instruction.Encodeset.Field" ? NameOf(value) : "";
                yield return (new Field(name, range.GetProperty("start").GetInt32(), width), bits);
            }
        }

        private static string Unquote(JsonElement value) => value.GetProperty("value").GetString()!.Trim('\'');

        /// <summary>Takes what a condition says apart: features the processor needs, and values that fields may not have.</summary>
        private static void Restrict(JsonElement condition, Encoding encoding)
        {
            switch (condition.GetProperty("_type").GetString())
            {
                case "AST.Bool" when condition.GetProperty("value").GetBoolean():
                    break;

                case "AST.BinaryOp" when condition.GetProperty("op").GetString() == "&&":
                    Restrict(condition.GetProperty("left"), encoding);
                    Restrict(condition.GetProperty("right"), encoding);
                    break;

                case "AST.BinaryOp" when condition.GetProperty("op").GetString() == "!=":
                    foreach (var pattern in Matching(condition, encoding))
                    {
                        encoding.Exclude(pattern);
                    }

                    break;

                case "AST.UnaryOp" when condition.GetProperty("op").GetString() == "!":
                    foreach (var pattern in PatternsOf(condition.GetProperty("expr"), encoding))
                    {
                        encoding.Exclude(pattern);
                    }

                    break;

                default:
                    encoding.Requirement = encoding.Requirement.And(RequirementOf(condition));
                    break;
            }
        }

        private static Requirement RequirementOf(JsonElement condition)
        {
            switch (condition.GetProperty("_type").GetString())
            {
                case "AST.Function" when condition.GetProperty("name").GetString() == "IsFeatureImplemented":
                    const string prefix = "FEAT_";
                    string feature = condition.GetProperty("arguments").EnumerateArray().Single().GetProperty("value").GetString()!;
                    return feature.StartsWith(prefix, StringComparison.Ordinal)
                        ? Requirement.Of(feature[prefix.Length..])
                        : throw new FormatException($"'{feature}' is not the name of a feature");

                case "AST.BinaryOp":
                    var left = RequirementOf(condition.GetProperty("left"));
                    var right = RequirementOf(condition.GetProperty("right"));
                    switch (condition.GetProperty("op").GetString())
                    {
                        case "&&":
                            return left.And(right);
                        case "||":
                            return left.Or(right);
                    }

                    break;
            }

            throw new FormatException($"a condition that is not understood: {condition}");
        }

        /// <summary>The patterns of which a word has to have one for a condition on fields to hold.</summary>
        private static List<Pattern> PatternsOf(JsonElement condition, Encoding encoding)
        {
            if (condition.GetProperty("_type").GetString() == "AST.BinaryOp")
            {
                switch (condition.GetProperty("op").GetString())
                {
                    case "&&":
                        var right = PatternsOf(condition.GetProperty("right"), encoding);
                        return [.. PatternsOf(condition.GetProperty("left"), encoding).SelectMany(_ => right, static (a, b) => a.And(b))];
                    case "==" or "IN":
                        return Matching(condition, encoding);
                }
            }

            throw new FormatException($"{encoding.Name} has a condition that is not understood: {condition}");
        }

        /// <summary>The patterns of a comparison of a field with a value or with a set of them.</summary>
        private static List<Pattern> Matching(JsonElement comparison, Encoding encoding)
        {
            var field = encoding.FieldNamed(comparison.GetProperty("left").GetProperty("value").GetString()!);
            var right = comparison.GetProperty("right");
            IEnumerable<JsonElement> values = right.GetProperty("_type").GetString() == "AST.Set" ? right.GetProperty("values").EnumerateArray() : [right];
            return [.. values.Select(value => Pattern.Of(Unquote(value), field.Start))];
        }
    }

    /// <summary>Adds what the description leaves out: the lines of omitted.txt, which says how they are written.</summary>
    internal static class Omitted
    {
        public static void Apply(string[] lines, List<Encoding> encodings)
        {
            var groups = encodings.ToLookup(static e => e.Groups[^1], StringComparer.Ordinal);
            for (int i = 0; i < lines.Length; i++)
            {
                try
                {
                    string[] words = lines[i].Split('#')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    switch (words)
                    {
                        case []:
                            break;
                        case ["reserved", string group, string fields, .. string[] mnemonics]:
                            Apply(groups[group], fields, mnemonics, static (encoding, pattern) =>
                            {
                                int before = encoding.Excluded.Count;
                                encoding.Exclude(pattern);
                                return encoding.Excluded.Count > before;
                            });
                            break;
                        case ["requires", string feature, string group, string fields, .. string[] mnemonics]:
                            Apply(groups[group], fields, mnemonics, (encoding, pattern) =>
                            {
                                if (pattern.Contradicts(encoding.Fixed))
                                {
                                    return false;
                                }

                                encoding.Additional.Add((pattern.Without(encoding.Fixed), encoding.Requirement.And(Requirement.Of(feature))));
                                return true;
                            });
                            break;
                        case ["optional", string group, .. string[] mnemonics]:
                            Apply(groups[group], fields: null, mnemonics, static (encoding, _) =>
                            {
                                bool hadRequirement = encoding.Requirement != Requirement.None;
                                encoding.Requirement = Requirement.None;
                                return hadRequirement;
                            });
                            break;
                        default:
                            throw new FormatException(
                                "this is neither 'reserved GROUP FIELDS [MNEMONIC...]' nor 'requires FEATURE GROUP FIELDS [MNEMONIC...]' nor 'optional GROUP MNEMONIC...'");
                    }
                }
                catch (FormatException e)
                {
                    throw new FormatException($"omitted.txt({i + 1}): {e.Message}");
                }
            }
        }

        private static void Apply(IEnumerable<Encoding> group, string? fields, string[] mnemonics, Func<Encoding, Pattern, bool> apply)
        {
            // What a line did for each of the instructions it names: an encoding of an instruction may have nothing to say it of
            var done = mnemonics.ToDictionary(static m => m, static _ => false, StringComparer.Ordinal);
            bool any = false;
            foreach (var encoding in group)
            {
                if (mnemonics.Length > 0 && !done.ContainsKey(encoding.Mnemonic))
                {
                    continue;
                }

                if (PatternOf(fields, encoding) is { } pattern && apply(encoding, pattern))
                {
                    any = true;
                    if (mnemonics.Length > 0)
                    {
                        done[encoding.Mnemonic] = true;
                    }
                }
            }

            if (!any || done.ContainsValue(false))
            {
                throw new FormatException("nothing new is said of " + (any ? string.Join(", ", done.Where(static d => !d.Value).Select(static d => d.Key)) : "any instruction"));
            }
        }

        /// <summary>The pattern of the fields, or null for an encoding that has other fields in their place.</summary>
        private static Pattern? PatternOf(string? fields, Encoding encoding)
        {
            var pattern = default(Pattern);
            foreach (string field in fields?.Split('&') ?? [])
            {
                if (field.Split('=') is not [string name, string bits])
                {
                    throw new FormatException($"'{field}' is not FIELD=BITS");
                }

                if (encoding.Fields.Find(f => f.Name == name) is not { } place)
                {
                    return null;
                }

                if (place.Width != bits.Length)
                {
                    throw new FormatException($"{name} has {place.Width} bits in {encoding.Name}, not {bits.Length}");
                }

                pattern = pattern.And(Pattern.Of(bits, place.Start));
            }

            return pattern;
        }
    }

    /// <summary>
    /// Finds the words that two encodings claim. There are none but the hints, each of which is also the instruction
    /// "hint" with a number: the decoder takes the encoding with more fixed bits, and that has to be all it needs to know.
    /// </summary>
    internal static class Overlaps
    {
        public static void Check(List<Encoding> encodings)
        {
            for (int i = 0; i < encodings.Count; i++)
            {
                for (int j = i + 1; j < encodings.Count; j++)
                {
                    var (a, b) = (encodings[i], encodings[j]);
                    if (a.Fixed.Contradicts(b.Fixed))
                    {
                        continue;
                    }

                    var both = a.Fixed.And(b.Fixed);
                    if (a.Excluded.Concat(b.Excluded).Any(e => !e.Contradicts(both) && e.Without(both).Mask == 0))
                    {
                        continue;
                    }

                    if (!(a.Groups[^1] == "hints" && b.Groups[^1] == "hints" && a.Fixed.Mask != b.Fixed.Mask && (both.Mask == a.Fixed.Mask || both.Mask == b.Fixed.Mask)))
                    {
                        throw new FormatException($"{a.Name} and {b.Name} have words in common");
                    }
                }
            }
        }
    }

    /// <summary>Writes the table as C#.</summary>
    internal sealed class TableWriter(List<Encoding> encodings, string notices)
    {
        private readonly StringBuilder _text = new();

        public string Write()
        {
            var requirements = new Numbering<string>();
            var exclusions = new Numbering<string>();
            var layouts = new Numbering<string>();
            var rows = new StringBuilder();
            var additional = new StringBuilder();
            requirements.NumberOf(Literal(Requirement.None));
            exclusions.NumberOf(Literal([]));
            layouts.NumberOf("");

            foreach (var encoding in encodings)
            {
                rows.Append(CultureInfo.InvariantCulture, $"        0x{encoding.Fixed.Value:X8}, 0x{encoding.Fixed.Mask:X8}, ");
                rows.Append(CultureInfo.InvariantCulture, $"{exclusions.NumberOf(Literal(encoding.Excluded))}, ");
                rows.Append(CultureInfo.InvariantCulture, $"{layouts.NumberOf(encoding.IsScalable ? "" : string.Join(", ", encoding.Fields.Select(Literal)))}, ");
                rows.Append(CultureInfo.InvariantCulture, $"{requirements.NumberOf(Literal(encoding.Requirement))}, // {encoding.Name}\n");
                foreach (var (pattern, requirement) in encoding.Additional)
                {
                    additional.Append(CultureInfo.InvariantCulture, $"        (A64Encoding.{encoding.Name}, 0x{pattern.Mask:X8}, 0x{pattern.Value:X8}, {requirements.NumberOf(Literal(requirement))}),\n");
                }
            }

            var features = encodings.SelectMany(static e => e.Additional.Select(static a => a.Requirement).Append(e.Requirement))
                .SelectMany(static r => r.Alternatives).SelectMany(static a => a).Distinct().Order(StringComparer.Ordinal);
            var fields = encodings.Where(static e => !e.IsScalable).SelectMany(static e => e.Fields).Select(static f => f.Name).Distinct().Order(StringComparer.Ordinal).ToList();

            // (the encodings of a group follow one another)
            var groups = new List<(string Name, string First)>();
            foreach (var encoding in encodings.Where(static e => !e.IsScalable))
            {
                if (groups.Count == 0 || groups[^1].Name != encoding.Groups[^1])
                {
                    groups.Add((encoding.Groups[^1], encoding.Name));
                }
            }

            if (groups.Select(static g => g.Name).Distinct().Count() != groups.Count || encodings.SkipWhile(static e => e.IsScalable).Any(static e => e.IsScalable))
            {
                throw new FormatException("the encodings of a group are not all together, or those of SVE and SME not before all others");
            }

            Line("// <auto-generated/>");
            Line("// Written by eng/aarch64/encodings.sh from Arm's Architecture Machine Readable Specification, which is under the");
            Line("// following terms, and from eng/aarch64/encodings/omitted.txt.");
            Line("//");
            foreach (string line in TermsOf(notices))
            {
                Line(line.Length > 0 ? "// " + line : "//");
            }

            Line();
            Line("#nullable enable");
            Line();
            Line("namespace Rilica.AArch64;");
            Line();
            Line("/// <summary>The encodings of the A64 instructions, by the names that Arm gives them.</summary>");
            Line("public enum A64Encoding : ushort");
            Line("{");
            Line("    /// <summary>A word that is no instruction.</summary>");
            Line("    None,");
            string? group = null;
            foreach (var encoding in encodings)
            {
                if (string.Join('/', encoding.Groups) is var own && own != group)
                {
                    Line();
                    Line($"    // {own}");
                    group = own;
                }

                Line($"    {encoding.Name},");
            }

            Line("}");
            Line();
            Line("/// <summary>");
            Line("/// The groups of encodings that have their fields in the same places, by Arm's names; not those of SVE and SME.");
            Line("/// </summary>");
            Line("public enum A64Group : byte");
            Line("{");
            Line("    /// <summary>That of a word that is no instruction, and of the instructions of SVE and SME.</summary>");
            Line("    None,");
            foreach (var (name, _) in groups)
            {
                Line($"    {name},");
            }

            Line("}");
            Line();
            Line("/// <summary>The features that instructions need, by Arm's names without <c>FEAT_</c>.</summary>");
            Line("public enum A64Feature : byte");
            Line("{");
            foreach (string feature in features)
            {
                Line($"    {feature},");
            }

            Line("}");
            Line();
            Line("/// <summary>The fields of instructions, by the names that Arm gives them.</summary>");
            Line("internal enum A64Field : byte");
            Line("{");
            foreach (string field in fields)
            {
                Line($"    {field},");
            }

            Line("}");
            Line();
            Line("public readonly partial struct A64Instruction");
            Line("{");
            foreach (string field in fields)
            {
                Line($"    public uint {field} => Field(A64Field.{field});");
            }

            Line("}");
            Line();
            Line("internal static partial class A64Table");
            Line("{");
            Line("    /// <summary>");
            Line("    /// Of each encoding but <see cref=\"A64Encoding.None\"/>: its fixed bits, which bits those are, and its numbers in");
            Line("    /// <see cref=\"Exclusions\"/>, <see cref=\"Layouts\"/> and <see cref=\"Requirements\"/>.");
            Line("    /// </summary>");
            Line("    private static ReadOnlySpan<uint> Rows =>");
            Line("    [");
            _text.Append(rows);
            Line("    ];");
            Line();
            Line("    /// <summary>The first encoding of each group, in their order.</summary>");
            Line("    private static ReadOnlySpan<ushort> FirstOfGroups =>");
            Line("    [");
            foreach (var (name, first) in groups)
            {
                Line($"        (ushort)A64Encoding.{first}, // {name}");
            }

            Line("    ];");
            Line();
            Line("    /// <summary>Words with the fixed bits of an encoding that are not that instruction: which bits, and what they are.</summary>");
            List("(uint Mask, uint Value)[][] Exclusions", exclusions);
            Line("    /// <summary>The fields that encodings have, but for SVE and SME, whose fields nothing reads.</summary>");
            List("(A64Field Field, byte Start, byte Width)[][] Layouts", layouts);
            Line("    /// <summary>What a processor has to have for an instruction.</summary>");
            List("A64Requirement[] Requirements", requirements, "", "");
            Line("    /// <summary>The numbers of the requirements that only some words of an encoding have.</summary>");
            Line("    private static readonly (A64Encoding Encoding, uint Mask, uint Value, int Requirement)[] RequirementsOfSome =");
            Line("    [");
            _text.Append(additional);
            Line("    ];");
            Line("}");
            return _text.ToString();
        }

        private void Line(string line = "") => _text.Append(line).Append('\n');

        private void List(string declaration, Numbering<string> values, string open = "[", string close = "]")
        {
            Line($"    private static readonly {declaration} =");
            Line("    [");
            for (int i = 0; i < values.Values.Count; i++)
            {
                Line($"        {open}{values.Values[i]}{close}, // {i}");
            }

            Line("    ];");
            Line();
        }

        private static string Literal(List<Pattern> patterns) =>
            string.Join(", ", patterns.OrderBy(static p => p.Mask).ThenBy(static p => p.Value).Select(static p => $"(0x{p.Mask:X8}, 0x{p.Value:X8})"));

        private static string Literal(Field field) => $"(A64Field.{field.Name}, {field.Start}, {field.Width})";

        private static string Literal(Requirement requirement) =>
            requirement.Alternatives is [[]]
                ? "A64Requirement.None"
                : $"new([{string.Join(", ", requirement.Alternatives.Select(static a => $"[{string.Join(", ", a.Select(static f => "A64Feature." + f))}]"))}])";

        /// <summary>Arm's terms, which are the block of text in the notices.</summary>
        private static string[] TermsOf(string notices)
        {
            const string open = "```text\n", close = "```";
            int start = notices.IndexOf(open, StringComparison.Ordinal);
            int end = start < 0 ? -1 : notices.IndexOf(close, start + open.Length, StringComparison.Ordinal);
            return end < 0
                ? throw new FormatException("the notices have no block of text with Arm's terms")
                : notices[(start + open.Length)..end].TrimEnd('\n').Split('\n');
        }

        /// <summary>Numbers values in the order they first come in.</summary>
        private sealed class Numbering<T> where T : notnull
        {
            private readonly Dictionary<T, int> _numbers = [];

            public List<T> Values { get; } = [];

            public int NumberOf(T value)
            {
                if (!_numbers.TryGetValue(value, out int number))
                {
                    number = Values.Count;
                    _numbers.Add(value, number);
                    Values.Add(value);
                }

                return number;
            }
        }
    }
}
