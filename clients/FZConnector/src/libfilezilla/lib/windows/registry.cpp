#include "../libfilezilla/glue/registry.hpp"
#include "../libfilezilla/string.hpp"

namespace fz {

regkey::~regkey()
{
	close();
}

regkey::regkey(HKEY const root, std::wstring const& subkey, bool readonly, regview v)
{
	open(root, subkey, readonly, v);
}

void regkey::close()
{
	if (key_) {
		RegCloseKey(*key_);
	}
}

bool regkey::open(HKEY const root, std::wstring const& subkey, bool readonly, regview v)
{
	close();

	HKEY result{};
	bool res{};

	DWORD flags{};
	if (v == regview_32) {
		flags |= KEY_WOW64_32KEY;
	}
	else if (v == regview_64) {
		flags |= KEY_WOW64_64KEY;
	}

	if (readonly) {
		res = RegOpenKeyExW(root, subkey.c_str(), 0, KEY_READ | flags, &result) == ERROR_SUCCESS;
	}
	else {
		res = RegCreateKeyExW(root, subkey.c_str(), 0, nullptr, 0, KEY_ALL_ACCESS | flags, nullptr, &result, nullptr) == ERROR_SUCCESS;
	}
	if (res) {
		key_ = result;
	}
	return res;
}

namespace {
std::wstring read_string(HKEY key, std::wstring const& name, DWORD size)
{
	std::wstring ret;
	ret.resize(size / sizeof(wchar_t));
	DWORD type{};
	if (RegQueryValueExW(key, name.c_str(), nullptr, &type, reinterpret_cast<unsigned char*>(ret.data()), &size) != ERROR_SUCCESS) {
		ret.clear();
	}
	else {
		ret.resize(size / sizeof(wchar_t));
		if (type != REG_BINARY) {
			while (!ret.empty() && !ret.back()) {
				ret.pop_back();
			}
		}
	}

	return ret;
}

uint64_t read_int(HKEY key, std::wstring const& name)
{
	uint64_t v{};
	DWORD size = 8;
	DWORD type{};
	if (RegQueryValueExW(key, name.c_str(), nullptr, &type, reinterpret_cast<unsigned char*>(&v), &size) != ERROR_SUCCESS) {
		v = 0;
	}

	return v;
}
}

uint64_t regkey::int_value(std::wstring const& name) const
{
	uint64_t ret{};

	if (key_) {
		DWORD type{};
		DWORD size{};
		if (RegQueryValueExW(*key_, name.c_str(), nullptr, &type, nullptr, &size) == ERROR_SUCCESS) {
			if (type == REG_SZ || type == REG_EXPAND_SZ || type == REG_BINARY || type == REG_MULTI_SZ) {
				ret = fz::to_integral<uint64_t>(read_string(*key_, name, size));
			}
			else if (type == REG_DWORD || type == REG_QWORD) {
				ret = read_int(*key_, name);
			}
		}
	}

	return ret;
}

}
