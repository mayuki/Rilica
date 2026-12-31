using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.LinuxSyscalls.Tests;

/// <summary>
/// Programs of C++ with its standard library, LLVM's libc++ and libc++abi (<c>eng/libcxx</c>): what catches an exception is
/// decided by the personality that every C++ program has, and what the library does with files, threads and clocks goes to the host.
/// </summary>
public sealed class CxxLibraryTests
{
    private const string Heading =
        """
        #include <cstdio>
        #include <cstdlib>
        #include <cstring>
        #include <exception>
        #include <memory>
        #include <stdexcept>
        #include <string>
        #include <vector>
        #define NOINLINE __attribute__((noinline))
        #define CHECK(...) do { if (!(__VA_ARGS__)) { std::printf("line %d: %s\n", __LINE__, #__VA_ARGS__); std::exit(1); } } while (0)

        // Does something, and gives the text of what is thrown
        template <class Exception = std::exception, class F> static std::string caught(F f) {
          try { f(); } catch (const Exception &e) { return e.what(); }
          return "nothing";
        }

        """;

    public static TheoryData<AddressModel> Models => [AddressModel.Isolated, AddressModel.Host];

    private static (int Code, string Output, string Error) Run(string source, AddressModel model, params string[] clangOptions)
    {
        using var program = LinuxProgram.BuildCxx(Heading + source, model, clangOptions);
        int code = -1;
        Exception? error = null;
        var thread = new Thread(() => error = Record.Exception(() => code = program.Run()), 8 << 20) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), $"The program does not end. It said: {program.Output}{program.Error}");
        return error is null ? (code, program.Output, program.Error) : throw error;
    }

    /// <summary>Runs a program that says what is wrong, and nothing if all is well.</summary>
    private static void Check(string source, AddressModel model, params string[] clangOptions) => Assert.Equal((0, "", ""), Run(source, model, clangOptions));

    // ---- What catches what ----

    [Theory]
    [MemberData(nameof(Models))]
    public void AnExceptionIsCaughtByItsBases(AddressModel model) => Check(
        """
        struct A { virtual ~A() {} int a = 1; }; struct B { virtual ~B() {} int b = 2; };
        struct Both : A, B { int c = 3; };
        struct Left : virtual A {}; struct Right : virtual A {}; struct Diamond : Left, Right {};
        struct Hidden : private A {};
        template <class T> static NOINLINE void raise(T value) { throw value; }

        int main() {
          int seen = 0;
          try { raise(Both()); } catch (B &b) { seen = b.b; }
          CHECK(seen == 2);
          try { raise(Diamond()); } catch (Right &r) { seen = r.a; }
          CHECK(seen == 1);
          try { raise(new Both); } catch (B *b) { seen = b->b; delete b; }
          CHECK(seen == 2);
          try { raise((Both *)nullptr); } catch (const B *b) { seen = b ? 0 : 5; }
          CHECK(seen == 5);
          try { raise(nullptr); } catch (int *p) { seen = p ? 0 : 6; }
          CHECK(seen == 6);
          try { raise("text"); } catch (char *) { seen = 0; } catch (const char *text) { seen = text[3]; }
          CHECK(seen == 't');
          try { raise(Hidden()); } catch (A &) { seen = 0; } catch (...) { seen = 7; }
          CHECK(seen == 7);
          try { raise(8L); } catch (int) { seen = 0; } catch (unsigned long) { seen = 0; } catch (long value) { seen = value; }
          CHECK(seen == 8);
        }
        """, model);

    [Theory]
    [MemberData(nameof(Models))]
    public void AnExceptionIsKeptThrownAgainAndNested(AddressModel model) => Check(
        """
        static int alive;
        struct Counted { int value; Counted(int value) : value(value) { alive++; } Counted(const Counted &other) : value(other.value) { alive++; } ~Counted() { alive--; } };

        int main() {
          std::exception_ptr kept;
          try { throw Counted(1); } catch (Counted &c) { c.value = 2; kept = std::current_exception(); }
          CHECK(alive == 1 && !std::current_exception());
          for (int i = 0; i < 3; i++)
            try { std::rethrow_exception(kept); } catch (const Counted &c) { CHECK(c.value == 2); }
          kept = nullptr;
          CHECK(alive == 0);

          try {
            try { throw Counted(3); } catch (...) { try { throw Counted(4); } catch (Counted &c) { CHECK(c.value == 4 && alive == 2); } throw; }
          } catch (Counted &c) { CHECK(c.value == 3 && alive == 1); }
          CHECK(alive == 0 && std::uncaught_exceptions() == 0);

          struct Notes { int *at; ~Notes() { *at = std::uncaught_exceptions(); } };
          int during = 0;
          try { Notes notes{&during}; throw 1; } catch (int) {}
          CHECK(during == 1);

          std::string all;
          try {
            try { throw std::runtime_error("inner"); } catch (...) { std::throw_with_nested(std::logic_error("outer")); }
          } catch (const std::exception &e) { all = e.what(); all += "/" + caught([&] { std::rethrow_if_nested(e); }); }
          CHECK(all == "outer/inner");
        }
        """, model);

    [Theory]
    [MemberData(nameof(Models))]
    public void TheLibraryThrows(AddressModel model) => Check(
        """
        #include <any>
        #include <functional>
        #include <ios>
        #include <map>
        #include <optional>
        #include <regex>
        #include <sstream>
        #include <system_error>
        #include <typeinfo>
        #include <variant>
        struct Shape { virtual ~Shape() {} }; struct Circle : Shape {};

        int main() {
          std::vector<int> numbers(3);
          CHECK(caught<std::out_of_range>([&] { (void)numbers.at(3); }) == "vector");
          CHECK(caught<std::length_error>([&] { numbers.reserve(numbers.max_size() + 1); }) == "vector");
          CHECK(caught<std::invalid_argument>([] { (void)std::stoi("none"); }) == "stoi: no conversion");
          CHECK(caught<std::out_of_range>([] { (void)std::stoi("99999999999"); }) == "stoi: out of range");
          CHECK(caught<std::out_of_range>([] { (void)std::map<int, int>().at(1); }) != "nothing");
          CHECK(caught<std::regex_error>([] { std::regex("(a"); }) != "nothing");
          CHECK(caught<std::ios_base::failure>([] { std::istringstream text("x"); text.exceptions(std::ios::failbit); int n; text >> n; }) != "nothing");
          CHECK(caught<std::system_error>([] { throw std::system_error(std::make_error_code(std::errc::no_such_file_or_directory), "file"); }) == "file: No such file or directory");
          CHECK(caught<std::bad_any_cast>([] { (void)std::any_cast<int>(std::any(1L)); }) == "bad any cast");
          CHECK(caught<std::bad_variant_access>([] { (void)std::get<int>(std::variant<int, long>(1L)); }) == "bad_variant_access");
          CHECK(caught<std::bad_optional_access>([] { (void)std::optional<int>().value(); }) == "bad_optional_access");
          CHECK(caught<std::bad_function_call>([] { std::function<void()>()(); }) != "nothing");
          CHECK(caught<std::bad_cast>([] { Shape shape; Shape &any = shape; (void)dynamic_cast<Circle &>(any); }) == "std::bad_cast");
          CHECK(caught<std::bad_typeid>([] { Shape *volatile none = nullptr; (void)typeid(*none).name(); }) == "std::bad_typeid");
          CHECK(caught<std::bad_alloc>([] { volatile size_t many = size_t(1) << 60; ::operator delete(::operator new(many)); }) == "std::bad_alloc");
        }
        """, model);

    [Theory]
    [MemberData(nameof(Models))]
    public void WhatIsDestroyedOnTheWayIsTheLibrarysToo(AddressModel model) => Check(
        """
        #include <algorithm>
        #include <list>
        #include <map>
        static int alive, copies;
        struct Item {
          int value;
          Item(int value = 0) : value(value) { alive++; }
          Item(const Item &other) : value(other.value) { if (++copies % 7 == 0) throw copies; alive++; }
          Item &operator=(const Item &) = default;
          ~Item() { alive--; }
          bool operator<(const Item &other) const { return value < other.value; }
        };

        int main() {
          int thrown = 0;
          for (int i = 0; i < 200; i++) {
            try {
              std::vector<Item> items;
              std::list<std::vector<Item>> lists;
              std::map<int, Item> map;
              for (int n = 0; n < 5; n++) { items.push_back(Item(5 - n)); map.emplace(n, items.back()); lists.push_back(items); }
              std::stable_sort(items.begin(), items.end());
            } catch (int) { thrown++; }
            CHECK(alive == 0);
          }
          CHECK(thrown == 200);
        }
        """, model);

    // (what a function may throw is in its type since C++17, and was asked when it threw before: "filters" in the tables)
    [Theory]
    [MemberData(nameof(Models))]
    public void AFunctionThrowsOnlyWhatItSays(AddressModel model)
    {
        const string Source =
            """
            static NOINLINE void one(int kind) throw(int, std::runtime_error) { if (kind == 1) throw 1; if (kind == 2) throw std::range_error("two"); throw 3.0; }
            int main() {
              try { one(1); } catch (int e) { CHECK(e == 1); }
              CHECK(caught([] { one(2); }) == "two");
              std::set_unexpected([] { std::puts("unexpected"); throw 4; });
              try { one(3); } catch (int e) { std::printf("%d instead\n", e); }
              std::set_unexpected([] { throw 5.0; });
              std::fflush(stdout);
              one(3);
            }
            """;
        var (code, output, error) = Run(Source, model, "-std=c++14", "-Wno-deprecated");
        Assert.Equal((134, "unexpected\n4 instead\n"), (code, output));
        Assert.Contains("terminating", error, StringComparison.Ordinal);
    }

    // ---- An exception that nothing catches ----

    [Theory]
    [MemberData(nameof(Models))]
    public void TheLibrarySaysWhatNothingCaught(AddressModel model)
    {
        Assert.Equal(
            (134, "", "libc++abi: terminating due to uncaught exception of type std::runtime_error: by nobody\n"),
            Run("int main() { throw std::runtime_error(\"by nobody\"); }", model));
        Assert.Equal(
            (3, "by the program's own: by nobody\n", ""),
            Run("""
                int main() {
                  std::set_terminate([] {
                    try { std::rethrow_exception(std::current_exception()); } catch (const std::exception &e) { std::printf("by the program's own: %s\n", e.what()); }
                    std::fflush(stdout);
                    std::_Exit(3);
                  });
                  throw std::runtime_error("by nobody");
                }
                """, model));
    }

    [Theory]
    [MemberData(nameof(Models))]
    public void AnExceptionThatMayNotLeaveEndsTheProgram(AddressModel model)
    {
        // (a function that says so, and a destructor that throws while another exception is on its way)
        Assert.Equal(
            (134, "libc++abi: terminating due to uncaught exception of type int\n"),
            CodeAndError("static NOINLINE void quiet(int n) noexcept { if (n) throw n; } int main() { try { quiet(1); } catch (...) { std::puts(\"no\"); } }"));
        Assert.Equal(
            (134, "libc++abi: terminating due to uncaught exception of type long\n"),
            CodeAndError("struct Throws { ~Throws() noexcept(false) { throw 1L; } }; int main() { try { Throws t; throw 2; } catch (...) { std::puts(\"no\"); } }"));

        (int, string) CodeAndError(string source)
        {
            var (code, output, error) = Run(source, model);
            Assert.Equal("", output);
            return (code, error);
        }
    }

    // ---- The rest of the library ----

    [Theory]
    [MemberData(nameof(Models))]
    public void TextIsReadAndWritten(AddressModel model)
    {
        var (code, output, error) = Run(
            """
            #include <charconv>
            #include <chrono>
            #include <format>
            #include <iomanip>
            #include <iostream>
            #include <locale>
            #include <regex>
            #include <sstream>
            int main() {
              std::cout << std::fixed << std::setprecision(3) << 3.14159 << ' ' << std::hex << std::showbase << 255 << std::dec << ' ' << std::setw(5) << std::left << "ab" << "| " << std::boolalpha << true << std::endl;
              std::cout << std::format("{:>6} {:08.3f} {:#x} {} {}", "x", 2.5, 255, 1e100, 0.1) << '\n';
              std::istringstream text("12 3.5 word"); int i; double d; std::string word; text >> i >> d >> word;
              std::cout << i << ' ' << d << ' ' << word << '\n';
              std::string pairs = "key=value; other=thing"; std::regex pair("(\\w+)=(\\w+)");
              for (std::sregex_iterator it(pairs.begin(), pairs.end(), pair), end; it != end; ++it) std::cout << (*it)[1] << "->" << (*it)[2] << ' ';
              char buffer[64]; auto end = std::to_chars(buffer, buffer + 64, 1.0 / 3, std::chars_format::scientific, 20);
              std::cout << std::string_view(buffer, end.ptr - buffer) << '\n';
              using namespace std::chrono;
              std::cout << std::format("{:%Y-%m-%d %H:%M:%S}", sys_seconds(1000000000s)) << ' ' << weekday(sys_days(2026y / 12 / 28)) << '\n';
              std::wcout << L"wide " << std::use_facet<std::numpunct<wchar_t>>(std::locale()).decimal_point() << std::endl;
              std::cerr << "to the other stream" << std::endl;
            }
            """, model);
        Assert.Equal("""
            3.142 0xff ab   | true
                 x 0002.500 0xff 1e+100 0.1
            12 3.500 word
            key->value other->thing 3.33333333333333314830e-01
            2001-09-09 01:46:40 Mon
            wide .

            """, output);
        Assert.Equal((0, "to the other stream\n"), (code, error));
    }

    [Theory]
    [MemberData(nameof(Models))]
    public void FilesAreFound(AddressModel model)
    {
        string directory = Directory.CreateTempSubdirectory("rilica-cxx-").FullName;
        try
        {
            using var program = LinuxProgram.BuildCxx(Heading +
                """
                #include <filesystem>
                #include <fstream>
                #include <set>
                namespace fs = std::filesystem;
                int main() {
                  fs::path root = "/tree";
                  CHECK(fs::create_directories(root / "a/b") && !fs::create_directories(root / "a"));
                  std::ofstream(root / "a/file.txt") << "one\ntwo\n";
                  std::ifstream in(root / "a/file.txt"); std::string line, all; while (std::getline(in, line)) all += line + ";"; in.close();
                  CHECK(all == "one;two;" && fs::file_size(root / "a/file.txt") == 8);
                  fs::copy(root / "a", root / "c", fs::copy_options::recursive); fs::rename(root / "c", root / "d");
                  std::set<std::string> names; for (auto &entry : fs::recursive_directory_iterator(root)) names.insert(entry.path().generic_string());
                  CHECK(names == std::set<std::string>{"/tree/a", "/tree/a/b", "/tree/a/file.txt", "/tree/d", "/tree/d/b", "/tree/d/file.txt"});
                  CHECK(fs::equivalent(root / "a/file.txt", root / "d/../a/file.txt") && !fs::equivalent(root / "a/file.txt", root / "d/file.txt"));
                  CHECK(caught<fs::filesystem_error>([&] { (void)fs::file_size(root / "none"); }).find("No such file or directory") != std::string::npos);
                  CHECK(fs::remove_all(root) == 7 && !fs::exists(root));
                }
                """, model, []);
            program.Host.RootDirectory = directory;
            Assert.Equal((0, "", ""), (program.Run(), program.Output, program.Error));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ThreadsPassExceptionsOn() => Check(
        """
        #include <atomic>
        #include <condition_variable>
        #include <future>
        #include <mutex>
        #include <thread>
        static std::atomic<int> ended;
        struct AtEnd { ~AtEnd() { ended++; } };

        int main() {
          auto task = std::async(std::launch::async, []() -> int { throw std::runtime_error("from a task"); });
          CHECK(caught([&] { task.get(); }) == "from a task");
          std::future<int> broken; { std::promise<int> promise; broken = promise.get_future(); }
          CHECK(caught<std::future_error>([&] { broken.get(); }) != "nothing");

          std::mutex mutex; std::condition_variable condition; bool ready = false; int total = 0; std::vector<std::thread> threads;
          for (int i = 1; i <= 4; i++) threads.emplace_back([&, i] {
            static thread_local AtEnd at_end; (void)&at_end;
            try { std::unique_lock lock(mutex); condition.wait(lock, [&] { return ready; }); total += i; throw i; } catch (int e) { std::lock_guard lock(mutex); total += 10 * e; }
          });
          { std::lock_guard lock(mutex); ready = true; }
          condition.notify_all();
          for (auto &thread : threads) thread.join();
          CHECK(total == 110 && ended == 4);

          // (waits with the kernel's futex, which libc++ asks for itself)
          std::atomic<int> turn = 0;
          std::thread other([&] { for (int i = 0; i < 100; i++) { turn.wait(2 * i); turn++; turn.notify_all(); } });
          for (int i = 0; i < 100; i++) { turn++; turn.notify_all(); turn.wait(2 * i + 1); }
          other.join();
          CHECK(turn == 200);
        }
        """, AddressModel.Host);

    [Theory]
    [MemberData(nameof(Models))]
    public void TheHostLearnsWhatALibraryThrew(AddressModel model)
    {
        using var library = LinuxProgram.BuildCxx(
            Heading + "extern \"C\" int parse(int n) { return std::stoi(std::string(n, 'x') + \"7\"); } extern \"C\" int uncaught() { return std::uncaught_exceptions(); }",
            model, [], "crt1-reactor.o", "parse", "uncaught");
        library.Initialize();
        for (int i = 1; i <= 100; i++)
        {
            var exception = Assert.Throws<Runtime.UnwindException>(() => library.Call<int>("parse", i));
            Assert.Contains("'St16invalid_argument'", exception.Message, StringComparison.Ordinal);
        }

        Assert.Equal((7, 0), (library.Call<int>("parse", 0), library.Call<int>("uncaught")));
    }

    /// <summary>All of the library, and not only what a program takes of it.</summary>
    [Theory]
    [MemberData(nameof(Models))]
    public void AllOfTheLibraryIsCompiled(AddressModel model)
    {
        Assert.SkipUnless(MuslSysroot.HasCxx, "The library of C++ is not in the sysroot (eng/libcxx/build.sh builds it).");
        var options = new CompiledProgram.Options { Initialize = false, Link = options => options.AddressModel = model };
        options.Archives.Add(MuslSysroot.ReadLibrary());
        using var program = CompiledProgram.Build(
            [.. MuslSysroot.ReadLibrary("libc++.a"), .. MuslSysroot.ReadLibrary("libc++abi.a"), MuslSysroot.ReadObject("crt1-reactor.o")], options);
        Assert.DoesNotContain(program.Linked.Imports, static import => !import.Name.StartsWith("__rilica_", StringComparison.Ordinal));
    }
}
