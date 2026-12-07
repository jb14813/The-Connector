#ifndef FILEZILLA_ENGINE_VERSION_HEADER
#define FILEZILLA_ENGINE_VERSION_HEADER

#include "visibility.h"

#include <string>

int64_t FZC_PUBLIC_SYMBOL ConvertToVersionNumber(wchar_t const* version);

struct FZC_PUBLIC_SYMBOL SystemVersion
{
	unsigned int major{};
	unsigned int minor{};

	explicit operator bool() const { return major != 0; }
};
SystemVersion FZC_PUBLIC_SYMBOL GetSystemVersion();

#endif
