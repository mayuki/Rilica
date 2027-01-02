// A libxml2.so.16 that only loads. NuGet's libLLVM for x64 Linux needs one of this name, which Ubuntu 26.04 has, and neither
// Ubuntu 24.04 nor Debian 13. LLVM reads and writes the manifests of Windows programs with it, which Rilica never asks for.
// Where there is none, LlvmLibrary loads this one first, and libLLVM then takes it for its own.
#define NEVER_CALLED(name) void name(void) { __builtin_trap(); }

NEVER_CALLED(xmlAddChild)
NEVER_CALLED(xmlCopyNamespace)
NEVER_CALLED(xmlDocDumpFormatMemoryEnc)
NEVER_CALLED(xmlDocGetRootElement)
NEVER_CALLED(xmlDocSetRootElement)
NEVER_CALLED(xmlFreeDoc)
NEVER_CALLED(xmlFreeNode)
NEVER_CALLED(xmlFreeNs)
NEVER_CALLED(xmlNewDoc)
NEVER_CALLED(xmlNewNs)
NEVER_CALLED(xmlNewProp)
NEVER_CALLED(xmlReadMemory)
NEVER_CALLED(xmlSetGenericErrorFunc)
NEVER_CALLED(xmlStrdup)
NEVER_CALLED(xmlUnlinkNode)

void (*xmlFree)(void *);
