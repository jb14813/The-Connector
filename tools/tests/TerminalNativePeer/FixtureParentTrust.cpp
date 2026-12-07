#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include "ConnectorPipeClient.h"
#include <bcrypt.h>
#include <fstream>
#include <filesystem>
#include <stdexcept>

// Fixture-only recorded parent trust; never a release build input.
namespace Connector::Shell
{
    HANDLE LockAndVerifyParentImage(HANDLE parent)
    {
        std::wstring path(32768, L'\0'); DWORD size = static_cast<DWORD>(path.size());
        if (!QueryFullProcessImageNameW(parent, 0, path.data(), &size)) throw std::runtime_error("Fixture parent query failed");
        path.resize(size);
        if (std::filesystem::path(path).filename() != L"ConnectorLaunchHarness.exe") throw std::runtime_error("Fixture parent name mismatch");
        HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
        if (file == INVALID_HANDLE_VALUE) throw std::runtime_error("Fixture parent lock failed");
        try
        {
            LARGE_INTEGER length{}; if (!GetFileSizeEx(file, &length) || length.QuadPart > 1024*1024) throw std::runtime_error("Fixture size invalid");
            std::vector<uint8_t> bytes(static_cast<size_t>(length.QuadPart)); DWORD read = 0;
            if (!ReadFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr) || read != bytes.size()) throw std::runtime_error("Fixture read failed");
            uint8_t digest[32]{};
            if (BCryptHash(BCRYPT_SHA256_ALG_HANDLE, nullptr, 0, bytes.data(), static_cast<ULONG>(bytes.size()), digest, 32) < 0) throw std::runtime_error("Fixture hash failed");
            constexpr char hex[] = "0123456789ABCDEF"; std::string actual;
            for (auto b : digest) { actual += hex[b >> 4]; actual += hex[b & 15]; }
            std::ifstream record(std::filesystem::path(path + L".sha256")); std::string expected; record >> expected;
            if (actual != expected) throw std::runtime_error("Fixture recorded parent hash mismatch");
            return file;
        }
        catch (...) { CloseHandle(file); throw; }
    }
}
