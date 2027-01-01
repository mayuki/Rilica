using Microsoft.CodeAnalysis.CSharp;
using Rilica.Cli.Toolchain;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>Patterns of names, names of types, and words of a shell.</summary>
public sealed class NameTests
{
    [Theory]
    [InlineData("foo", "foo", true)]
    [InlineData("foo", "foo2", false)]
    [InlineData("foo*", "foo", true)]
    [InlineData("foo*", "foobar", true)]
    [InlineData("*", "", true)]
    [InlineData("*_end", "a_end_end", true)]
    [InlineData("*_end", "a_end_", false)]
    [InlineData("a*b*c", "a_b_b_c", true)]
    [InlineData("a*b*c", "a_c_b", false)]
    [InlineData("f?o", "foo", true)]
    [InlineData("f?o", "fo", false)]
    [InlineData("lua[_L]*", "lua_close", true)]
    [InlineData("lua[_L]*", "luaV_execute", false)]
    [InlineData("v[0-9a]", "v7", true)]
    [InlineData("v[0-9a]", "va", true)]
    [InlineData("v[0-9a]", "vb", false)]
    [InlineData("v[!0-9]", "vb", true)]
    [InlineData("v[^0-9]", "v7", false)]
    [InlineData("v[]-]", "v]", true)]
    [InlineData("v[]-]", "v-", true)]
    [InlineData("a.b", "a_b", false)]
    public void MatchesNamesAsALinkerDoes(string pattern, string name, bool matches) => Assert.Equal(matches, new Glob(pattern).Matches(name));

    [Theory]
    [InlineData("v[")]
    [InlineData("v[]")]
    [InlineData("v[!")]
    [InlineData("v[0-9")]
    public void RefusesAPatternWithoutItsEnd(string pattern) => Assert.Throws<ToolchainException>(() => new Glob(pattern));

    [Theory]
    [InlineData("app", "App")]
    [InlineData("my-tool", "MyTool")]
    [InlineData("my_tool", "MyTool")]
    [InlineData("_my--tool_", "MyTool")]
    [InlineData("MyTool", "MyTool")]
    [InlineData("qjsC", "QjsC")]
    [InlineData("Tools.App", "Tools.App")]
    [InlineData("tools.my_app", "Tools.MyApp")]
    [InlineData("tools.my-app", "ToolsMyApp")]
    [InlineData("lua5.4", "Lua5_4")]
    [InlineData("sqlite3", "Sqlite3")]
    [InlineData("tool-2", "Tool2")]
    [InlineData("tool2-3d", "Tool2_3d")]
    [InlineData("7z", "_7z")]
    [InlineData("true", "True")]
    [InlineData("圧縮-tool", "圧縮Tool")]
    [InlineData("élan", "Élan")]
    [InlineData("क्\u200Dष", "क्ष")]
    [InlineData("-", "_")]
    public void MakesAClassOfTheNameOfAProgram(string assembly, string type)
    {
        Assert.Equal(type, AssemblyNames.ClassOf(assembly));
        Assert.Equal(type, AssemblyNames.ReadNamespace(type));
    }

    /// <summary>Not to be changed: programs of C# that use such libraries have these names in their source.</summary>
    [Theory]
    [InlineData("Foo", "Foo")]
    [InlineData("My.Lib", "My.Lib")]
    [InlineData("libz", "libz")]
    [InlineData("lua5.4", "lua5_4")]
    [InlineData("7z", "_7z")]
    [InlineData("my-app", "my_app")]
    [InlineData("My.Lib-2", "My_Lib_2")]
    [InlineData("a..b", "a__b")]
    [InlineData("圧縮", "圧縮")]
    [InlineData("Lib\u2163", "Lib\u2163")]
    [InlineData("\u2163.a", "\u2163.a")]
    [InlineData("\u304B\u3099", "\u304B\u3099")]
    [InlineData("\u3099a", "_\u3099a")]
    [InlineData("हिन्दी", "हिन्दी")]
    [InlineData("क्\u200Dष", "क्ष")]
    [InlineData("a\u203Fb", "a\u203Fb")]
    [InlineData("\u0663", "_\u0663")]
    [InlineData("x²", "x_")]
    [InlineData("a😀", "a__")]
    public void MakesANamespaceOfTheNameOfAFile(string assembly, string @namespace)
    {
        Assert.Equal(@namespace, AssemblyNames.NamespaceOf(assembly));
        Assert.Equal(@namespace, AssemblyNames.ReadNamespace(@namespace));

        // The name of the file, where it is one of C#, finds the namespace
        byte[] library = CSharp.CompileLibrary("library", $"namespace {@namespace} {{ public class Exports; }}");
        CSharp.CompileLibrary("user", $"class User : {(AssemblyNames.ReadNamespace(assembly) is null ? @namespace : assembly)}.Exports;", library);
    }

    [Fact]
    public void HasTheLettersOfCSharp()
    {
        for (int i = 0; i <= char.MaxValue; i++)
        {
            char c = (char)i;
            bool isLeftOut = char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format;
            Assert.True(AssemblyNames.IsName($"{c}") == SyntaxFacts.IsIdentifierStartCharacter(c), $"U+{i:X4} at the start");
            Assert.True(AssemblyNames.IsName($"a{c}") == (SyntaxFacts.IsIdentifierPartCharacter(c) && !isLeftOut), $"U+{i:X4}");
        }
    }

    [Theory]
    [InlineData("a-b/c.d", "a-b/c.d")]
    [InlineData("", "''")]
    [InlineData("a b", "'a b'")]
    [InlineData("it's", @"'it'\''s'")]
    [InlineData("$HOME", "'$HOME'")]
    public void WritesOneWordForAShell(string text, string word) => Assert.Equal(word, Shell.Quote(text));
}
