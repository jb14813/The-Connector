#include "pch.h"
#include "../TerminalSettingsModel/CascadiaSettings.h"
#include "../TerminalSettingsModel/ConnectorPolicy.h"
#include "../TerminalSettingsModel/ApplicationState.h"
#include "../TerminalSettingsModel/FileUtils.h"
#include "JsonTestClass.h"
#include <til/io.h>
#include <shlobj.h>
#include <TraceLoggingProvider.h>

TRACELOGGING_DECLARE_PROVIDER(g_hSettingsModelProvider);

namespace Model = winrt::Microsoft::Terminal::Settings::Model;
namespace Impl = Model::implementation;
namespace Policy = Microsoft::Terminal::ConnectorPolicy;
using namespace WEX::TestExecution;

namespace SettingsModelUnitTests
{
    class ConnectorSettingsTests
    {
        TEST_CLASS(ConnectorSettingsTests);
        TEST_METHOD(HostileJsonKeepsOnlyFixedAppearanceAndActions);
        TEST_METHOD(EmptyDefaultsStayCuratedAndCaptionPreferenceRoundTrips);
        TEST_METHOD(FragmentActionsCannotEnterTheFixedProfileModel);
        TEST_METHOD(DisabledDiscoveryEntriesLeaveTheFixedModelUnchanged);
        TEST_METHOD(StateFilesRetainOnlyNonPayloadMetadata);
        TEST_METHOD(SettingsPathIgnoresPortableMarker);
        TEST_METHOD(ModelTelemetryProviderIsNotRegistered);
        TEST_METHOD(OnlyRetainedSettingsPagesAreNavigable);
        TEST_METHOD(PresentationAndTerminalOptionsRoundTrip);
        TEST_METHOD(MalformedModelInputIsRejected);
        TEST_METHOD(AtomicReplacementFailurePreservesOriginalBytes);
        TEST_METHOD(EffectiveTerminalSettingsNeverEnableOsc52);
        TEST_METHOD(ApplicationDisplayNameIdentifiesConnector);
    };

    void ConnectorSettingsTests::ApplicationDisplayNameIdentifiesConnector()
    {
        VERIFY_ARE_EQUAL(winrt::hstring{L"The Connector Terminal"}, Model::CascadiaSettings::ApplicationDisplayName());
    }

    void ConnectorSettingsTests::EffectiveTerminalSettingsNeverEnableOsc52()
    {
        const auto settings = winrt::make_self<Impl::CascadiaSettings>(std::string_view{"{}"});
        const auto profile = settings->ActiveProfiles().GetAt(0);
        profile.AllowVtClipboardWrite(true);
        const auto effective = Model::TerminalSettings::CreateWithProfile(*settings, profile, nullptr);
        VERIFY_IS_FALSE(effective.DefaultSettings().AllowVtClipboardWrite());
    }

    void ConnectorSettingsTests::PresentationAndTerminalOptionsRoundTrip()
    {
        const auto settings = winrt::make_self<Impl::CascadiaSettings>(std::string_view{R"({"profiles":{"defaults":{
            "icon":"X","compatibility.input.forceVT":true,"compatibility.allowDECRQCRA":true}}})"});
        const auto profile = settings->ActiveProfiles().GetAt(0);
        VERIFY_ARE_EQUAL(winrt::hstring{L"X"}, profile.Icon().Path());
        VERIFY_IS_TRUE(profile.ForceVTInput());
        VERIFY_IS_TRUE(profile.AllowVtChecksumReport());
        const auto text = Json::writeString(Json::StreamWriterBuilder{}, settings->ToJson());
        const auto roundTrip = winrt::make_self<Impl::CascadiaSettings>(std::string_view{text});
        VERIFY_ARE_EQUAL(winrt::hstring{L"X"}, roundTrip->ActiveProfiles().GetAt(0).Icon().Path());
        VERIFY_IS_TRUE(roundTrip->ActiveProfiles().GetAt(0).ForceVTInput());
        VERIFY_IS_TRUE(roundTrip->ActiveProfiles().GetAt(0).AllowVtChecksumReport());
        VERIFY_IS_TRUE(Policy::IsFixedProfile(roundTrip->ActiveProfiles().GetAt(0)));
    }

    void ConnectorSettingsTests::MalformedModelInputIsRejected()
    {
        bool rejected = false;
        try { const auto invalid = winrt::make_self<Impl::CascadiaSettings>(std::string_view{"{broken"}); }
        catch (const winrt::hresult_error& error)
        {
            VERIFY_ARE_EQUAL(static_cast<HRESULT>(WEB_E_INVALID_JSON_STRING), static_cast<HRESULT>(error.code()));
            rejected = true;
        }
        VERIFY_IS_TRUE(rejected);
        // Separate constructor observation, not a reimplementation of AppLogic retention.
        const auto valid = winrt::make_self<Impl::CascadiaSettings>(std::string_view{"{}"});
        VERIFY_IS_TRUE(Policy::IsFixedProfile(valid->ActiveProfiles().GetAt(0)));
    }

    void ConnectorSettingsTests::AtomicReplacementFailurePreservesOriginalBytes()
    {
        GUID id{};
        VERIFY_SUCCEEDED(CoCreateGuid(&id));
        auto folder = std::filesystem::path{wil::GetModuleFileNameW<std::wstring>(wil::GetModuleInstanceHandle())}.parent_path();
        folder /= L"ConnectorSettingsWriteFixtures";
        folder /= ::Microsoft::Console::Utils::GuidToString(id);
        std::filesystem::create_directories(folder);
        const auto path = folder / L"settings.json";
        auto temporary = path;
        temporary += L".tmp";
        const std::string original = R"({"initialRows":37})";
        const std::string replacement = R"({"initialRows":51})";
        til::io::write_utf8_string_to_file_atomic(path, original);
        wil::unique_hfile held{CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr)};
        VERIFY_IS_TRUE(static_cast<bool>(held));
        HRESULT failure = S_OK;
        try { til::io::write_utf8_string_to_file_atomic(path, replacement); }
        catch (const wil::ResultException& error) { failure = error.GetErrorCode(); }
        // The real Windows rename-over-open-destination reports ACCESS_DENIED.
        VERIFY_ARE_EQUAL(HRESULT_FROM_WIN32(ERROR_ACCESS_DENIED), failure);
        VERIFY_ARE_EQUAL(original, til::io::read_file_as_utf8_string_if_exists(path));
        VERIFY_ARE_EQUAL(replacement, til::io::read_file_as_utf8_string_if_exists(temporary));
        const auto oldModel = winrt::make_self<Impl::CascadiaSettings>(std::string_view{original});
        VERIFY_ARE_EQUAL(37, oldModel->GlobalSettings().InitialRows());
        held.reset();
        til::io::write_utf8_string_to_file_atomic(path, replacement);
        VERIFY_ARE_EQUAL(replacement, til::io::read_file_as_utf8_string_if_exists(path));
        VERIFY_IS_FALSE(std::filesystem::exists(temporary));
        // Retain only this unique fixture-owned file as bounded failure evidence.
    }

    void ConnectorSettingsTests::HostileJsonKeepsOnlyFixedAppearanceAndActions()
    {
        const std::string_view json = R"({
            "defaultProfile":"{11111111-1111-1111-1111-111111111111}",
            "startupActions":"new-tab cmd.exe",
            "disabledProfileSources":[],
            "compatibility.allowHeadless":true,
            "debugFeatures":true,
            "firstWindowPreference":"persistedWindowLayout",
            "profiles":{
                "defaults":{"font":{"face":"Consolas","size":17},"historySize":4321,
                    "commandline":"cmd.exe","environment":{"EVIL":"yes"},"compatibility.allowOSC52":true},
                "list":[
                    {"guid":"{11111111-1111-1111-1111-111111111111}","name":"cmd","commandline":"cmd.exe"},
                    {"guid":"{22222222-2222-2222-2222-222222222222}","name":"WSL","source":"Windows.Terminal.Wsl"},
                    {"guid":"{33333333-3333-3333-3333-333333333333}","name":"Azure","source":"Windows.Terminal.Azure"},
                    {"guid":"{976d1c7d-7a49-4e5a-9471-f818a1bb7900}","name":"replaced",
                        "commandline":"ssh.exe example","source":"evil.fragment","elevate":true,
                        "colorScheme":"Campbell","tabTitle":"my title",
                        "experimental.pixelShaderPath":"C:\\evil.hlsl",
                        "unfocusedAppearance":{"experimental.pixelShaderPath":"C:\\evil2.hlsl","opacity":75}}
                ]},
            "actions":[
                {"id":"test.input","name":"Send approved","command":{"action":"sendInput","input":"hello"}},
                {"id":"test.execute","name":"Execute denied","command":{"action":"wt","commandline":"cmd.exe"}}
            ]
        })";
        const auto settings = winrt::make_self<Impl::CascadiaSettings>(json);
        VERIFY_ARE_EQUAL(1u, settings->AllProfiles().Size());
        VERIFY_ARE_EQUAL(1u, settings->ActiveProfiles().Size());
        const auto profile = settings->ActiveProfiles().GetAt(0);
        VERIFY_IS_TRUE(Policy::IsFixedProfile(profile));
        VERIFY_ARE_EQUAL(winrt::hstring{L"Consolas"}, profile.FontInfo().FontFace());
        VERIFY_ARE_EQUAL(17.0, profile.FontInfo().FontSize());
        VERIFY_ARE_EQUAL(4321, profile.HistorySize());
        VERIFY_ARE_EQUAL(winrt::hstring{L"my title"}, profile.TabTitle());
        VERIFY_IS_TRUE(settings->GlobalSettings().StartupActions().empty());
        VERIFY_IS_FALSE(settings->GlobalSettings().DebugFeaturesEnabled());
        VERIFY_IS_FALSE(settings->GlobalSettings().AllowHeadless());
        VERIFY_ARE_EQUAL(Model::FirstWindowPreference::DefaultProfile, settings->GlobalSettings().FirstWindowPreference());
        VERIFY_IS_NOT_NULL(settings->GlobalSettings().ActionMap().GetActionByID(L"test.input"));
        VERIFY_IS_NULL(settings->GlobalSettings().ActionMap().GetActionByID(L"test.execute"));
        const auto serialized = settings->ToJson();
        const auto roundTrip = winrt::make_self<Impl::CascadiaSettings>(std::string_view{Json::writeString(Json::StreamWriterBuilder{}, serialized)});
        VERIFY_ARE_EQUAL(1u, roundTrip->AllProfiles().Size());
        VERIFY_IS_TRUE(Policy::IsFixedProfile(roundTrip->AllProfiles().GetAt(0)));
        VERIFY_ARE_EQUAL(17.0, roundTrip->AllProfiles().GetAt(0).FontInfo().FontSize());
        VERIFY_IS_FALSE(serialized.isMember("startupActions"));
    }

    void ConnectorSettingsTests::EmptyDefaultsStayCuratedAndCaptionPreferenceRoundTrips()
    {
        const auto defaults = winrt::make_self<Impl::CascadiaSettings>(std::string_view{});
        VERIFY_ARE_EQUAL(1u, defaults->AllProfiles().Size());
        VERIFY_IS_TRUE(Policy::IsFixedProfile(defaults->AllProfiles().GetAt(0)));
        VERIFY_IS_FALSE(defaults->GlobalSettings().ShowTabsInTitlebar());
        const auto explicitSetting = winrt::make_self<Impl::CascadiaSettings>(std::string_view{R"({"showTabsInTitlebar":true,"showTerminalTitleInTitlebar":false})"});
        VERIFY_IS_TRUE(explicitSetting->GlobalSettings().ShowTabsInTitlebar());
        VERIFY_IS_FALSE(explicitSetting->GlobalSettings().ShowTitleInTitlebar());
        const auto serialized = Json::writeString(Json::StreamWriterBuilder{}, explicitSetting->ToJson());
        const auto roundTrip = winrt::make_self<Impl::CascadiaSettings>(std::string_view{serialized});
        VERIFY_IS_TRUE(roundTrip->GlobalSettings().ShowTabsInTitlebar());
        VERIFY_IS_FALSE(roundTrip->GlobalSettings().ShowTitleInTitlebar());
    }

    void ConnectorSettingsTests::FragmentActionsCannotEnterTheFixedProfileModel()
    {
        Impl::SettingsLoader loader{"{}", "{}"};
        loader.MergeInboxIntoUserSettings();
        loader.MergeFragmentIntoUserSettings(L"test.fragment", L"", R"({
            "actions":[{"id":"fragment.input","name":"Fragment input","command":{"action":"sendInput","input":"untrusted fragment"}}]
        })");
        loader.FinalizeLayering();
        const auto settings = winrt::make_self<Impl::CascadiaSettings>(std::move(loader));
        VERIFY_ARE_EQUAL(1u, settings->AllProfiles().Size());
        VERIFY_IS_NULL(settings->GlobalSettings().ActionMap().GetActionByID(L"fragment.input"));
    }

    void ConnectorSettingsTests::DisabledDiscoveryEntriesLeaveTheFixedModelUnchanged()
    {
        // The controller forbids running stock OS discovery just to obtain RED.
        // Entry bodies are removed and inspected before this post-change test.
        Impl::SettingsLoader loader{"{}", "{}"};
        loader.GenerateProfiles();
        loader.GenerateExtensionPackagesFromProfileGenerators();
        loader.FindFragmentsAndMergeIntoUserSettings(false);
        loader.FindFragmentsAndMergeIntoUserSettings(true);
        VERIFY_ARE_EQUAL(size_t{1}, loader.inboxSettings.profiles.size());
        VERIFY_ARE_EQUAL(size_t{1}, loader.userSettings.profiles.size());
        VERIFY_IS_TRUE(loader.extensionPackageMap.empty());
        VERIFY_IS_TRUE(Impl::SettingsLoader::LoadExtensionPackages().empty());
        loader.ApplyRuntimeInitialSettings();
        loader.MergeInboxIntoUserSettings();
        loader.FinalizeLayering();
        const auto settings = winrt::make_self<Impl::CascadiaSettings>(std::move(loader));
        VERIFY_IS_TRUE(Policy::IsFixedProfile(settings->ActiveProfiles().GetAt(0)));
        VERIFY_ARE_EQUAL(0u, settings->Extensions().Size());
    }

    void ConnectorSettingsTests::OnlyRetainedSettingsPagesAreNavigable()
    {
        for (const auto page : {L"GlobalAppearance_Nav", L"Interaction_Nav", L"Rendering_Nav", L"ColorSchemes_Nav", L"Actions_Nav"})
        {
            VERIFY_IS_TRUE(Policy::IsAllowedSettingsPage(page));
        }
        for (const auto page : {L"Launch_Nav", L"Compatibility_Nav", L"NewTabMenu_Nav", L"Extensions_Nav", L"GlobalProfile_Nav", L"AddProfile", L"OpenJson_Nav", L"", L"unknown"})
        {
            VERIFY_IS_FALSE(Policy::IsAllowedSettingsPage(page));
        }
    }

    void ConnectorSettingsTests::ModelTelemetryProviderIsNotRegistered()
    {
        // Read the actual loaded provider state, not the enabled keyword mask.
        // The locked SDK's TraceLoggingRegister stores the EventRegister handle
        // here; zero means this DLL did not register a telemetry provider.
        VERIFY_ARE_EQUAL(REGHANDLE{0}, g_hSettingsModelProvider->RegHandle);
    }

    void ConnectorSettingsTests::SettingsPathIgnoresPortableMarker()
    {
        const auto output = std::filesystem::path{wil::GetModuleFileNameW<std::wstring>(wil::GetModuleInstanceHandle())}.parent_path();
        const auto marker = output / L".portable";
        VERIFY_IS_FALSE(std::filesystem::exists(marker));
        til::io::write_utf8_string_to_file_atomic(marker, "fixture only");
        const auto cleanup = wil::scope_exit([&] { DeleteFileW(marker.c_str()); });
        wil::unique_cotaskmem_string local;
        VERIFY_SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, KF_FLAG_NO_PACKAGE_REDIRECTION, nullptr, &local));
        const auto expected = std::filesystem::path{local.get()} / L"TheConnector" / L"Terminal";
        VERIFY_ARE_EQUAL(expected.wstring(), Model::GetBaseSettingsPath().wstring());
        VERIFY_IS_FALSE(Model::IsPortableMode());
        VERIFY_ARE_EQUAL(expected.wstring(), Model::GetReleaseSettingsPath().wstring());
    }

    void ConnectorSettingsTests::StateFilesRetainOnlyNonPayloadMetadata()
    {
        GUID id{};
        VERIFY_SUCCEEDED(CoCreateGuid(&id));
        auto folder = std::filesystem::path{wil::GetModuleFileNameW<std::wstring>(wil::GetModuleInstanceHandle())}.parent_path();
        folder /= L"ConnectorStateFixtures";
        folder /= ::Microsoft::Console::Utils::GuidToString(id);
        std::filesystem::create_directories(folder);
        const auto path = folder / L"state.json";
        til::io::write_utf8_string_to_file_atomic(path, R"({
            "settingsHash":"old-hash","dismissedMessages":[],"dismissedBadges":["badge"],
            "recentCommands":["private command"],"allowedCommandlines":["cmd.exe"],
            "persistedWindowLayouts":[{"tabLayout":[{"action":"sendInput","input":"private terminal data"}]}],
            "generatedProfiles":["{11111111-1111-1111-1111-111111111111}"],
            "sshFolderGenerated":true,"unknownPayload":"must not round-trip"
        })");
        const auto state = winrt::make_self<Impl::ApplicationState>(folder);
        VERIFY_ARE_EQUAL(winrt::hstring{L"old-hash"}, state->SettingsHash());
        VERIFY_IS_TRUE(state->BadgeDismissed(L"badge"));
        VERIFY_IS_NULL(state->RecentCommands());
        VERIFY_IS_NULL(state->AllowedCommandlines());
        VERIFY_IS_NULL(state->PersistedWindowLayouts());
        VERIFY_IS_TRUE(state->GeneratedProfiles().empty());
        VERIFY_IS_FALSE(state->SSHFolderGenerated());
        // Existing in-memory APIs stay real; they cannot re-enable disk payloads.
        state->RecentCommands(winrt::single_threaded_vector<winrt::hstring>({L"in-memory only"}));
        state->SettingsHash(L"new-hash");
        state->Flush();
        const auto disk = JsonTestClass::VerifyParseSucceeded(til::io::read_file_as_utf8_string_if_exists(path));
        VERIFY_ARE_EQUAL(std::string{"new-hash"}, disk["settingsHash"].asString());
        VERIFY_ARE_EQUAL(3u, disk.size());
        VERIFY_IS_TRUE(disk.isMember("dismissedMessages"));
        VERIFY_IS_TRUE(disk.isMember("dismissedBadges"));
        VERIFY_IS_FALSE(disk.isMember("recentCommands"));
        VERIFY_IS_FALSE(disk.isMember("allowedCommandlines"));
        VERIFY_IS_FALSE(disk.isMember("persistedWindowLayouts"));
        VERIFY_IS_FALSE(disk.isMember("generatedProfiles"));
        VERIFY_IS_FALSE(disk.isMember("sshFolderGenerated"));
        VERIFY_IS_FALSE(disk.isMember("unknownPayload"));
        // Retain this small test-owned artifact for review; never touch user state.
    }
}
