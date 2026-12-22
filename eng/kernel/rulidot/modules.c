/* SPDX-License-Identifier: MIT */
/*
 * What Rulidot's host and the parts of a kernel's side say to each other goes through the kernel: for each import
 * module M that such a part answers (the kernel's CPU for guest code, the input, Ethernet and vsock drivers), the
 * kernel exports M_words (the address of a page of text), M_option, M_text and M_close, and each of the last three
 * calls the part's Option, Text or Close with that page. See Rulidot's KernelPart.
 *
 * Rulidot's module linker writes these functions into the kernel's WebAssembly module (eng/kernel-modules,
 * KernelLinker). A kernel that is compiled from LLVM IR has no module to write them into: here they are as C, and
 * are compiled and linked with the kernel. This file is compiled as one with the CPU contract's imports that the
 * module linker generates (--emit-cpu), which reserve the page and export rulidot_cpu_words: the linker takes an
 * archive's member for a symbol that is asked for, and nothing asks for these functions but the host.
 */
#include <stdint.h>

#define RULIDOT_PAGE_SIZE 4096

char *rulidot_cpu_words(void);

#define RULIDOT_MODULE(module)                                                                            \
	__attribute__((import_module(#module), import_name("Option")))                                    \
	int32_t module##_Option(uint64_t words, uint64_t size);                                           \
	__attribute__((import_module(#module), import_name("Text")))                                      \
	int32_t module##_Text(int32_t kind, int32_t index, uint64_t words, uint64_t size);                \
	__attribute__((import_module(#module), import_name("Close")))                                     \
	void module##_Close(void);                                                                        \
	__attribute__((export_name(#module "_option"), used))                                             \
	int32_t module##_option(void)                                                                     \
	{                                                                                                 \
		return module##_Option((uint64_t)rulidot_cpu_words(), RULIDOT_PAGE_SIZE);                 \
	}                                                                                                 \
	__attribute__((export_name(#module "_text"), used))                                               \
	int32_t module##_text(int32_t kind, int32_t index)                                                \
	{                                                                                                 \
		return module##_Text(kind, index, (uint64_t)rulidot_cpu_words(), RULIDOT_PAGE_SIZE);      \
	}                                                                                                 \
	__attribute__((export_name(#module "_close"), used))                                              \
	void module##_close(void)                                                                         \
	{                                                                                                 \
		module##_Close();                                                                         \
	}

/* The modules share the one page, which the CPU's imports reserve and export. */
#define RULIDOT_WORDS(module)                                                                             \
	__attribute__((export_name(#module "_words"), used))                                              \
	char *module##_words(void)                                                                        \
	{                                                                                                 \
		return rulidot_cpu_words();                                                               \
	}

RULIDOT_MODULE(rulidot_cpu)

RULIDOT_MODULE(rulidot_input)
RULIDOT_WORDS(rulidot_input)

RULIDOT_MODULE(rulidot_net)
RULIDOT_WORDS(rulidot_net)

RULIDOT_MODULE(rulidot_vsock)
RULIDOT_WORDS(rulidot_vsock)
