// Copyright (c) The Connector contributors.
// Licensed under the MIT license.
#pragma once

#include <Windows.h>
#include <filesystem>
#include <fstream>
#include <string>

// Only the native test executable includes this boundary mock. The production
// settings model and saved-command Store retain their normal filesystem code.
namespace ConnectorTestIsolation
{
    using KnownFolderPath = HRESULT(WINAPI*)(const GUID&, DWORD, HANDLE, PWSTR*);
    inline KnownFolderPath originalKnownFolderPath{};
    inline std::wstring localAppData;
    inline constexpr GUID localAppDataId{ 0xF1B32785, 0x6FBA, 0x4FCF, { 0x9D, 0x55, 0x7B, 0x8E, 0x7F, 0x15, 0x70, 0x91 } };

    inline void Check(bool condition)
    {
        if (!condition) throw ref new Platform::FailureException(L"Native test filesystem isolation failed.");
    }

    inline HRESULT WINAPI GetKnownFolderPath(const GUID& id, DWORD flags, HANDLE token, PWSTR* path) noexcept
    {
        if (!IsEqualGUID(id, localAppDataId)) return originalKnownFolderPath(id, flags, token, path);
        if (!path) return E_POINTER;
        *path = nullptr;
        const auto size = (localAppData.size() + 1) * sizeof(wchar_t);
        const auto result = static_cast<PWSTR>(CoTaskMemAlloc(size));
        if (!result) return E_OUTOFMEMORY;
        memcpy(result, localAppData.c_str(), size);
        *path = result;
        return S_OK;
    }

    struct Boundary
    {
        ULONG_PTR* slot{};
        ULONG_PTR original{};

        ~Boundary()
        {
            if (slot)
            {
                DWORD protection{};
                if (VirtualProtect(slot, sizeof(*slot), PAGE_READWRITE, &protection))
                {
                    InterlockedExchangePointer(reinterpret_cast<void* volatile*>(slot), reinterpret_cast<void*>(original));
                    DWORD ignored{};
                    VirtualProtect(slot, sizeof(*slot), protection, &ignored);
                }
            }
        }

        void Initialize()
        {
            namespace fs = std::filesystem;
            const auto packageRoot = fs::canonical(fs::path{ Windows::ApplicationModel::Package::Current->InstalledLocation->Path->Data() });
            auto artifactRoot = packageRoot / L"ConnectorTestArtifacts";
            std::ifstream config{ packageRoot / L"ConnectorTestArtifactRoot.txt" };
            std::string configuredRoot;
            if (std::getline(config, configuredRoot)) artifactRoot = fs::u8path(configuredRoot);
            Check(artifactRoot.is_absolute());
            fs::create_directories(artifactRoot);
            artifactRoot = fs::canonical(artifactRoot);
            GUID id{};
            Check(SUCCEEDED(CoCreateGuid(&id)));
            wchar_t uniqueId[40]{};
            Check(StringFromGUID2(id, uniqueId, ARRAYSIZE(uniqueId)) != 0);
            const auto runRoot = artifactRoot / uniqueId;
            fs::create_directories(runRoot / L"LocalAppData");
            Check(fs::canonical(runRoot).parent_path() == artifactRoot);
            localAppData = fs::canonical(runRoot / L"LocalAppData").wstring();
            Check(SetEnvironmentVariableW(L"THECONNECTOR_NATIVE_TEST_ARTIFACT_ROOT", runRoot.c_str()) != FALSE);
            std::wofstream latest{ packageRoot / L"ConnectorTestLastRun.txt", std::ios::trunc };
            latest << runRoot.wstring();
            latest.close();
            Check(latest.good());

            // This DLL has no eager settings singleton. Patch its one import
            // before InitializeComponent or TAEF can activate any model type.
            const auto module = LoadPackagedLibrary(L"Microsoft.Terminal.Settings.Model.dll", 0);
            Check(module != nullptr);
            const auto base = reinterpret_cast<unsigned char*>(module);
            const auto dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
            Check(dos->e_magic == IMAGE_DOS_SIGNATURE);
            const auto nt = reinterpret_cast<IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
            Check(nt->Signature == IMAGE_NT_SIGNATURE);
            const auto imports = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
            Check(imports.VirtualAddress != 0);
            for (auto descriptor = reinterpret_cast<IMAGE_IMPORT_DESCRIPTOR*>(base + imports.VirtualAddress); descriptor->Name; ++descriptor)
            {
                if (!descriptor->OriginalFirstThunk) continue;
                auto name = reinterpret_cast<IMAGE_THUNK_DATA*>(base + descriptor->OriginalFirstThunk);
                auto address = reinterpret_cast<IMAGE_THUNK_DATA*>(base + descriptor->FirstThunk);
                for (; name->u1.AddressOfData; ++name, ++address)
                {
                    if (IMAGE_SNAP_BY_ORDINAL(name->u1.Ordinal)) continue;
                    const auto imported = reinterpret_cast<IMAGE_IMPORT_BY_NAME*>(base + name->u1.AddressOfData);
                    if (strcmp(reinterpret_cast<const char*>(imported->Name), "SHGetKnownFolderPath") != 0) continue;
                    Check(slot == nullptr);
                    slot = &address->u1.Function;
                    original = *slot;
                    originalKnownFolderPath = reinterpret_cast<KnownFolderPath>(original);
                    DWORD protection{};
                    Check(VirtualProtect(slot, sizeof(*slot), PAGE_READWRITE, &protection) != FALSE);
                    InterlockedExchangePointer(reinterpret_cast<void* volatile*>(slot), reinterpret_cast<void*>(&GetKnownFolderPath));
                    DWORD ignored{};
                    Check(VirtualProtect(slot, sizeof(*slot), protection, &ignored) != FALSE);
                }
            }
            Check(slot != nullptr);
            // Verify the real projected API did not cache the user's path
            // before the boundary was installed. Then prove the singleton
            // reads its state from this fresh directory before writing it.
            const auto settingsPath = Microsoft::Terminal::Settings::Model::CascadiaSettings::SettingsPath;
            const auto settingsRoot = fs::path{ localAppData } / L"TheConnector" / L"Terminal";
            Check(fs::canonical(fs::path{ settingsPath->Data() }.parent_path()) == fs::canonical(settingsRoot));
            {
                std::ofstream seed{ settingsRoot / L"state.json" };
                seed << "{\"settingsHash\":\"connector-native-isolation-probe\"}";
                seed.close();
                Check(seed.good());
            }
            const auto state = Microsoft::Terminal::Settings::Model::ApplicationState::SharedInstance();
            Check(state->SettingsHash == L"connector-native-isolation-probe");
            state->SettingsHash = L"";
            state->Flush();
            std::wofstream evidence{ runRoot / L"test-filesystem-boundary.txt" };
            evidence << L"TestHostApp only: Microsoft.Terminal.Settings.Model.dll SHGetKnownFolderPath(FOLDERID_LocalAppData)\n"
                     << L"Isolated LocalAppData: " << localAppData << L'\n'
                     << L"Production SettingsPath verified: " << settingsPath->Data() << L'\n'
                     << L"Production ApplicationState singleton isolated read and flush verified.\n";
            evidence.close();
            Check(evidence.good());
        }
    };

    inline void Initialize()
    {
        static Boundary boundary;
        boundary.Initialize();
    }
}
