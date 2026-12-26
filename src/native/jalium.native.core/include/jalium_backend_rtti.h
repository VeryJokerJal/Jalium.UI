#pragma once

// Android loads the backends in separate dlopen groups. Give their common
// polymorphic interfaces a key function in core so every DSO imports the same
// type_info. Keep capability destructors protected and after the operations.
// Other platforms and static builds retain their original declarations.
#if defined(__ANDROID__) && !defined(JALIUM_STATIC)
#define JALIUM_BACKEND_DTOR(Type) virtual ~Type()
#define JALIUM_CAPABILITY_DTOR(Type) virtual ~Type()
#else
#define JALIUM_BACKEND_DTOR(Type) virtual ~Type() = default
#define JALIUM_CAPABILITY_DTOR(Type) ~Type() = default
#endif
