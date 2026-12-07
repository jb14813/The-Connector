#include "ConnectorPipeClient.h"
#include <wintrust.h>
#include <softpub.h>
#include <wincrypt.h>
#include <filesystem>
#include <stdexcept>

namespace Connector::Shell
{
    namespace
    {
        std::vector<uint8_t> VerifiedLeaf(const std::wstring& path)
        {
            WINTRUST_FILE_INFO file{sizeof(file)}; file.pcwszFilePath = path.c_str();
            WINTRUST_DATA data{sizeof(data)};
            data.dwUIChoice = WTD_UI_NONE; data.dwUnionChoice = WTD_CHOICE_FILE;
            data.pFile = &file; data.dwStateAction = WTD_STATEACTION_VERIFY;
            data.dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL;
            GUID action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
            std::vector<uint8_t> leaf;
            const auto status = WinVerifyTrust(nullptr, &action, &data);
            if (status == ERROR_SUCCESS)
            {
                const auto provider = WTHelperProvDataFromStateData(data.hWVTStateData);
                const auto signer = provider ? WTHelperGetProvSignerFromChain(provider, 0, FALSE, 0) : nullptr;
                const auto certificate = signer ? WTHelperGetProvCertFromChain(signer, 0) : nullptr;
                if (certificate && certificate->pCert && certificate->pCert->cbCertEncoded > 0 && certificate->pCert->cbCertEncoded <= 65536)
                    leaf.assign(certificate->pCert->pbCertEncoded, certificate->pCert->pbCertEncoded + certificate->pCert->cbCertEncoded);
            }
            data.dwStateAction = WTD_STATEACTION_CLOSE; WinVerifyTrust(nullptr, &action, &data);
            if (status != ERROR_SUCCESS || leaf.empty()) throw std::runtime_error("Connector image signature is not trusted.");
            return leaf;
        }
    }

    HANDLE LockAndVerifyParentImage(HANDLE parent)
    {
        std::wstring parentPath(32768, L'\0'); DWORD length = static_cast<DWORD>(parentPath.size());
        if (!QueryFullProcessImageNameW(parent, 0, parentPath.data(), &length)) throw std::runtime_error("Parent image query failed.");
        parentPath.resize(length);
        if (_wcsicmp(std::filesystem::path(parentPath).filename().c_str(), L"TheConnector.exe") != 0) throw std::runtime_error("Unexpected parent apphost.");
        HANDLE guard = CreateFileW(parentPath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (guard == INVALID_HANDLE_VALUE) throw std::runtime_error("Unable to lock parent image.");
        try
        {
            FILE_ATTRIBUTE_TAG_INFO attributes{};
            if (!GetFileInformationByHandleEx(guard, FileAttributeTagInfo, &attributes, sizeof(attributes)) || (attributes.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT))
                throw std::runtime_error("Parent image reparse point rejected.");
            std::wstring own(32768, L'\0'); const auto ownLength = GetModuleFileNameW(nullptr, own.data(), static_cast<DWORD>(own.size()));
            if (ownLength == 0 || ownLength >= own.size()) throw std::runtime_error("Companion image query failed.");
            own.resize(ownLength);
            // Read the leaf from successful WinVerifyTrust state, not a subject or
            // an unrelated certificate merely present in the embedded PKCS#7.
            if (VerifiedLeaf(parentPath) != VerifiedLeaf(own)) throw std::runtime_error("Parent/companion signing leaf mismatch.");
            return guard;
        }
        catch (...) { CloseHandle(guard); throw; }
    }
}
