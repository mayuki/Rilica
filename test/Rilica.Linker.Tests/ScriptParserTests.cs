using Rilica.Linker.Script;

namespace Rilica.Linker.Tests;

public class ScriptParserTests
{
    [Fact]
    public void ParsesAssignmentsSectionsAndPatterns()
    {
        var script = ScriptParser.Parse(
            """
            # 1 "vmlinux.lds.S"
            SECTIONS
            {
             zeroptr = 0;
             . = 0x00010000;
             __init_begin = .;
             .head.text : AT(ADDR(.head.text) - 0) { KEEP(*(.head.text)) }
             . = ALIGN((1 << 12)); .init.data : AT(ADDR(.init.data) - 0) { KEEP(*(SORT(___kentry+*))) *(.init.data .init.data.*) . = ALIGN(16); __setup_start = .; KEEP(*(.init.setup)) __setup_end = .; }
             .data : { . = init_stack + ((1 << 12) << (2)); *(.data .data.[0-9a-zA-Z_]* .data..L*) CONSTRUCTORS }
             /* a comment */
             /DISCARD/ : { *(.modinfo) *(.exit.data .exit.data.*) }
            }
            jiffies = jiffies_64;
            """);

        Assert.Collection(
            script.Commands,
            c => Assert.Equal("zeroptr", Assert.IsType<Assignment>(c).Symbol),
            c =>
            {
                var dot = Assert.IsType<Assignment>(c);
                Assert.True(dot.IsLocationCounter);
                Assert.Equal(0x10000UL, Assert.IsType<NumberExpression>(dot.Value).Value);
            },
            c => Assert.Equal("__init_begin", Assert.IsType<Assignment>(c).Symbol),
            c =>
            {
                var head = Assert.IsType<OutputSection>(c);
                Assert.Equal(".head.text", head.Name);
                var input = Assert.IsType<InputDescription>(Assert.Single(head.Commands));
                Assert.True(input.Keep);
                Assert.Equal("*", input.FilePattern);
                Assert.Equal([new SectionPattern(".head.text", SortOrder.None)], input.Sections);
            },
            c => Assert.IsType<CallExpression>(Assert.IsType<Assignment>(c).Value),
            c =>
            {
                var init = Assert.IsType<OutputSection>(c);
                Assert.Equal(".init.data", init.Name);
                Assert.Equal(6, init.Commands.Count);
                var sorted = Assert.IsType<InputDescription>(init.Commands[0]);
                Assert.Equal([new SectionPattern("___kentry+*", SortOrder.ByName)], sorted.Sections);
                var plain = Assert.IsType<InputDescription>(init.Commands[1]);
                Assert.Equal([".init.data", ".init.data.*"], plain.Sections.Select(s => s.Pattern));
                Assert.Equal("__setup_start", Assert.IsType<Assignment>(init.Commands[3]).Symbol);
            },
            c =>
            {
                var data = Assert.IsType<OutputSection>(c);
                Assert.Equal(".data", data.Name);
                Assert.IsType<BinaryExpression>(Assert.IsType<Assignment>(data.Commands[0]).Value);
                var input = Assert.IsType<InputDescription>(data.Commands[1]);
                Assert.Equal([".data", ".data.[0-9a-zA-Z_]*", ".data..L*"], input.Sections.Select(s => s.Pattern));
            },
            c =>
            {
                var discard = Assert.IsType<OutputSection>(c);
                Assert.True(discard.IsDiscard);
                Assert.Equal(2, discard.Commands.Count);
            },
            c =>
            {
                var jiffies = Assert.IsType<Assignment>(c);
                Assert.Equal("jiffies", jiffies.Symbol);
                Assert.Equal("jiffies_64", Assert.IsType<SymbolExpression>(jiffies.Value).Name);
            });
    }

    [Fact]
    public void ParsesExpressionsWithCPrecedence()
    {
        var script = ScriptParser.Parse("a = 1 + 2 * 3 << 1 == 14 ? MAX(4, 5) : ~0; b += 010; c = 4K; PROVIDE(d = DEFINED(a) ? ADDR(.text) : 0);");
        var a = Assert.IsType<ConditionalExpression>(Assert.IsType<Assignment>(script.Commands[0]).Value);
        var equal = Assert.IsType<BinaryExpression>(a.Condition);
        Assert.Equal("==", equal.Operator);
        Assert.Equal("<<", Assert.IsType<BinaryExpression>(equal.Left).Operator);

        var b = Assert.IsType<Assignment>(script.Commands[1]);
        Assert.Equal(AssignmentOperator.Add, b.Operator);
        Assert.Equal(8UL, Assert.IsType<NumberExpression>(b.Value).Value);
        Assert.Equal(4096UL, Assert.IsType<NumberExpression>(Assert.IsType<Assignment>(script.Commands[2]).Value).Value);
        Assert.True(Assert.IsType<Assignment>(script.Commands[3]).IsProvide);
    }

    [Fact]
    public void ReportsWhereAScriptIsWrong()
    {
        var error = Assert.Throws<ScriptException>(() => ScriptParser.Parse("SECTIONS {\n .data : { *(.data) }\n MEMORY\n}", "bad.lds"));
        Assert.StartsWith("bad.lds:", error.Message);
    }
}
