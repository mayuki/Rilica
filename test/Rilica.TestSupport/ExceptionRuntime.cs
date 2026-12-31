using Rilica.IR;

namespace Rilica.TestSupport;

/// <summary>
/// The little of a C++ runtime that <c>throw</c> and <c>catch</c> need, written for the tests from what the Itanium C++ ABI says:
/// libc++abi's functions above those that the linker makes. A type is caught by exactly itself, since the bases of a class are
/// nothing that Rilica has a part in, and what catches a pointer gets the address of the pointer that was thrown. It needs no C
/// library.
/// </summary>
public static class ExceptionRuntime
{
    /// <summary>What a C++ program is compiled with that is linked with <see cref="Source"/>.</summary>
    public static string[] ClangOptions => ["-x", "c++", "-std=c++14", "-fexceptions", "-fcxx-exceptions", "-Wno-dynamic-exception-spec"];

    /// <summary>The runtime and a C++ program that is linked with it, as modules.</summary>
    public static Module[] Modules(string program, string optimization = "-O1", string triple = Clang.TripleAArch64, params string[] options) =>
    [
        Clang.CompileToModule(program, triple, [optimization, .. ClangOptions, .. options]),
        Clang.CompileToModule(Source, triple, ["-O1"]),
    ];

    /// <summary>
    /// The runtime, in C. <c>exceptions_alive</c> says how many exceptions have not been deleted. What ends the program,
    /// <c>std::terminate</c>, is weak, so that a test can have its own.
    /// </summary>
    public const string Source =
        """
        typedef unsigned long number;
        enum { FOREIGN = 1, HANDLER_FOUND = 6, INSTALL_CONTEXT = 7, CONTINUE_UNWIND = 8 };
        enum { SEARCH_PHASE = 1, CLEANUP_PHASE = 2, HANDLER_FRAME = 4 };

        struct unwind { number class; void (*cleanup)(int, struct unwind *); number own[2]; };
        extern int _Unwind_RaiseException(struct unwind *);
        extern void _Unwind_DeleteException(struct unwind *);
        extern number _Unwind_GetLanguageSpecificData(void *), _Unwind_GetRegionStart(void *), _Unwind_GetIP(void *);
        extern void _Unwind_SetIP(void *, number), _Unwind_SetGR(void *, int, number);

        /* An exception: what is known of it, what the unwinder is given, and the object that was thrown */
        struct thrown {
          const void *type;
          void (*destroy)(void *);
          struct thrown *next;
          int handlers, is_used;
          struct unwind unwind;
          __attribute__((aligned(16))) char object[64];
        };

        static struct thrown pool[256];
        static _Thread_local struct thrown *caught;

        static struct thrown *of_object(void *object) { return (struct thrown *)((char *)object - __builtin_offsetof(struct thrown, object)); }
        static struct thrown *of_unwind(void *unwind) { return (struct thrown *)((char *)unwind - __builtin_offsetof(struct thrown, unwind)); }

        int exceptions_alive(void) {
          int count = 0;
          for (int i = 0; i < 256; i++)
            count += __atomic_load_n(&pool[i].is_used, __ATOMIC_ACQUIRE);
          return count;
        }

        __attribute__((weak, noreturn)) void _ZSt9terminatev(void) { __builtin_trap(); }

        void *__cxa_allocate_exception(number size) {
          for (int i = 0; i < 256; i++) {
            int unused = 0;
            if (size <= 64 && __atomic_compare_exchange_n(&pool[i].is_used, &unused, 1, 0, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE))
              return pool[i].object;
          }
          _ZSt9terminatev();
        }

        void __cxa_free_exception(void *object) { __atomic_store_n(&of_object(object)->is_used, 0, __ATOMIC_RELEASE); }

        static void delete_exception(int reason, struct unwind *unwind) {
          struct thrown *thrown = of_unwind(unwind);
          if (thrown->destroy)
            thrown->destroy(thrown->object);
          __cxa_free_exception(thrown->object);
        }

        void *__cxa_begin_catch(void *unwind) {
          struct thrown *thrown = of_unwind(unwind);
          thrown->handlers = (thrown->handlers < 0 ? -thrown->handlers : thrown->handlers) + 1;
          if (caught != thrown) {
            thrown->next = caught;
            caught = thrown;
          }
          return thrown->object;
        }

        void __cxa_end_catch(void) {
          struct thrown *thrown = caught;
          if (thrown->handlers < 0) {
            /* (thrown again: it goes on, and is another function's to delete) */
            if (++thrown->handlers == 0)
              caught = thrown->next;
          } else if (--thrown->handlers == 0) {
            caught = thrown->next;
            _Unwind_DeleteException(&thrown->unwind);
          }
        }

        const void *__cxa_current_exception_type(void) { return caught ? caught->type : 0; }

        __attribute__((noreturn)) static void raise(struct thrown *thrown) {
          _Unwind_RaiseException(&thrown->unwind);
          __cxa_begin_catch(&thrown->unwind);
          _ZSt9terminatev();
        }

        __attribute__((noreturn)) void __cxa_throw(void *object, const void *type, void (*destroy)(void *)) {
          struct thrown *thrown = of_object(object);
          thrown->type = type;
          thrown->destroy = destroy;
          thrown->handlers = 0;
          thrown->unwind = (struct unwind){0x54534554432B2B00, delete_exception, {0, 0}};
          raise(thrown);
        }

        __attribute__((noreturn)) void __cxa_rethrow(void) {
          if (!caught)
            _ZSt9terminatev();
          caught->handlers = -caught->handlers;
          raise(caught);
        }

        /* An exception that a function's specification does not have */
        __attribute__((noreturn)) void __cxa_call_unexpected(void *unwind) {
          __cxa_begin_catch(unwind);
          _ZSt9terminatev();
        }

        /* What a type is, is where its description is. (The descriptions of classes name these) */
        const void *_ZTIi[] = {0, "i"}, *_ZTIl[] = {0, "l"}, *_ZTId[] = {0, "d"}, *_ZTIPKc[] = {0, "PKc"};
        void *_ZTVN10__cxxabiv117__class_type_infoE[4], *_ZTVN10__cxxabiv120__si_class_type_infoE[4];

        static number unsigned_of(const unsigned char **at) {
          number value = 0;
          for (int shift = 0;; shift += 7) {
            unsigned char byte = *(*at)++;
            value |= (number)(byte & 0x7F) << shift;
            if (byte < 0x80)
              return value;
          }
        }

        static long signed_of(const unsigned char **at) {
          number value = 0;
          int shift = 0;
          unsigned char byte;
          do {
            byte = *(*at)++;
            value |= (number)(byte & 0x7F) << shift;
            shift += 7;
          } while (byte >= 0x80);
          return shift < 64 && (byte & 0x40) ? (long)(value | ~0ul << shift) : (long)value;
        }

        static int is_in_list(const unsigned char *list, const void *const *types, const void *type) {
          for (number index; (index = unsigned_of(&list)) != 0;)
            if (types[-(long)index] == type)
              return 1;
          return 0;
        }

        int __gxx_personality_v0(int version, int actions, number class, struct unwind *unwind, void *context) {
          const unsigned char *at = (const unsigned char *)_Unwind_GetLanguageSpecificData(context);
          number start = _Unwind_GetRegionStart(context), place = _Unwind_GetIP(context) - 1 - start;
          if (version != 1 || *at++ != 0xFF || *at++ != 0x00)
            return 3;
          number to_types = unsigned_of(&at);
          const void *const *types = (const void *const *)(at + to_types);
          if (*at++ != 0x01)
            return 3;
          number length = unsigned_of(&at);
          const unsigned char *records = at + length;
          while (at < records) {
            number first = unsigned_of(&at), size = unsigned_of(&at), pad = unsigned_of(&at), action = unsigned_of(&at);
            if (place < first || place >= first + size)
              continue;
            if (pad == 0)
              return CONTINUE_UNWIND;
            long selector = 0;
            int cleans = action == 0;
            for (const unsigned char *record = records + action - 1; action != 0;) {
              long wanted = signed_of(&record);
              const unsigned char *link = record;
              long next = signed_of(&record);
              const void *type = of_unwind(unwind)->type;
              if (wanted > 0 ? !types[-wanted] || types[-wanted] == type
                             : wanted < 0 && !is_in_list((const unsigned char *)types - wanted - 1, types, type)) {
                selector = wanted;
                break;
              }
              cleans |= wanted == 0;
              if (next == 0)
                break;
              record = link + next;
            }
            if (actions & SEARCH_PHASE)
              return selector ? HANDLER_FOUND : CONTINUE_UNWIND;
            if (!selector && !cleans)
              return CONTINUE_UNWIND;
            _Unwind_SetGR(context, __builtin_eh_return_data_regno(0), (number)unwind);
            _Unwind_SetGR(context, __builtin_eh_return_data_regno(1), (number)(actions & HANDLER_FRAME ? selector : 0));
            _Unwind_SetIP(context, start + pad);
            return INSTALL_CONTEXT;
          }
          return CONTINUE_UNWIND;
        }

        """;
}
