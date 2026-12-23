/* SPDX-License-Identifier: MIT */
/*
 * The hooks of the C# libraries that are linked into a kernel (eng/kernel/rulidot/build.sh --module): a method that
 * runs once when the kernel initializes ([KernelInit]), and a method that is a read-only file at the root of procfs
 * ([ProcFile]). The kernel calls a hook by its number, rulidot_modules.Invoke(number, buffer, time), with a buffer
 * on its stack for what the hook writes: a line of the log, or the file's content. See Rulidot's ModuleImports.
 *
 * Rulidot's module linker writes this into the kernel's WebAssembly module (eng/kernel-modules, HookLinker): it
 * puts a function of its own in the table where proc_version_init was, and gives every file a function. A kernel
 * that is compiled from LLVM IR is linked from objects, so here it is C: an initcall of its own, which the
 * kernel's linker script places like any other, and nothing of the kernel's sources is changed for it.
 *
 * This file is compiled as one with modules.c, after the list of the hooks that `rilica modules` makes of the
 * libraries (hooks.h): RULIDOT_HOOK_CAPACITY, the size of the buffer, and RULIDOT_HOOKS(INIT, FILE), which names
 * every hook with its number, INIT(number) or FILE(number, "name"). The provider that answers the import is made
 * of the same libraries by the same tool (Rulidot.Kernel.Hooks.dll), so the numbers are the same on both sides.
 * No header of the kernel is read: what is called is declared here as the kernel declares it, and no structure of
 * the kernel is looked into.
 */

RULIDOT_MODULE(rulidot_modules)
RULIDOT_WORDS(rulidot_modules)

__attribute__((import_module("rulidot_modules"), import_name("Invoke")))
int32_t rulidot_modules_Invoke(int32_t hook, uint64_t buffer, int64_t time);

struct seq_file;
struct proc_dir_entry;

int64_t ktime_get(void);
int _printk(const char *format, ...);
int seq_write(struct seq_file *file, const void *data, unsigned long length);
struct proc_dir_entry *proc_create_single_data(const char *name, unsigned short mode, struct proc_dir_entry *parent,
					       int (*show)(struct seq_file *, void *), void *data);

#define RULIDOT_ENOMEM 12
#define RULIDOT_NOTHING(...)

/* A hook of the initialization: what it wrote is a line of the log. The format is constant, so that a '%' in the
 * line is a character of it and nothing that printk reads an argument for. */
__attribute__((unused))
static int rulidot_hook_init(int hook)
{
	char buffer[RULIDOT_HOOK_CAPACITY];
	int count = rulidot_modules_Invoke(hook, (uint64_t)buffer, ktime_get());

	if (count > 0)
		_printk("%s\n", buffer);
	return count < 0 ? count : 0;
}

/* A file is read: what the hook wrote is its content, and seq_file does the rest (a part of it, a seek, the copy
 * to the reader). Nothing, or the hook's error, is the result as it is. */
__attribute__((unused))
static int rulidot_hook_show(struct seq_file *file, int hook)
{
	char buffer[RULIDOT_HOOK_CAPACITY];
	int count = rulidot_modules_Invoke(hook, (uint64_t)buffer, ktime_get());

	if (count <= 0)
		return count;
	seq_write(file, buffer, count);
	return 0;
}

/* procfs calls a file's function with the file, and the hook's number is in no structure that would have to be
 * known here: each file has a function of its own. */
#define RULIDOT_SHOW(hook, name)                                                                         \
	static int rulidot_hook_show_##hook(struct seq_file *file, void *unused)                         \
	{                                                                                                \
		return rulidot_hook_show(file, hook);                                                    \
	}
RULIDOT_HOOKS(RULIDOT_NOTHING, RULIDOT_SHOW)

/* The hooks of the initialization in the order of their numbers, then the files: a hook that fails ends the
 * initcall with its error before any file is there, and the kernel goes on booting. */
static int rulidot_modules_init(void)
{
	int result;

#define RULIDOT_INIT(hook)                                                                               \
	result = rulidot_hook_init(hook);                                                                \
	if (result)                                                                                      \
		return result;
	RULIDOT_HOOKS(RULIDOT_INIT, RULIDOT_NOTHING)

#define RULIDOT_FILE(hook, name)                                                                         \
	if (!proc_create_single_data(name, 0444, 0, rulidot_hook_show_##hook, 0))                        \
		return -RULIDOT_ENOMEM;
	RULIDOT_HOOKS(RULIDOT_NOTHING, RULIDOT_FILE)

	result = 0;
	return result;
}

/* fs_initcall_sync(rulidot_modules_init): after every initcall of the level at which the kernel makes its own
 * files of procfs (fs_initcall: proc_version_init, where Rulidot's module linker hooks in), in whatever order the
 * objects are linked, and before the initramfs is unpacked. An entry is the function's address, as the kernel's
 * own entries are where the architecture has no relative ones. */
__attribute__((section(".initcall5s.init"), used))
static int (*const rulidot_modules_initcall)(void) = rulidot_modules_init;
