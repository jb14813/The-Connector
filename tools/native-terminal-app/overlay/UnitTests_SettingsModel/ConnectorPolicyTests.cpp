#include "pch.h"
#include "../TerminalSettingsModel/ActionAndArgs.h"
#include "../TerminalSettingsModel/Command.h"
#include "../TerminalSettingsModel/ActionMap.h"
#include "../TerminalSettingsModel/CascadiaSettings.h"
#include "JsonTestClass.h"
#include "../TerminalSettingsModel/ConnectorPolicy.h"
#include "../TerminalSettingsModel/AllShortcutActions.h"

namespace Model = winrt::Microsoft::Terminal::Settings::Model;
namespace Impl = Model::implementation;
namespace Policy = Microsoft::Terminal::ConnectorPolicy;
using namespace WEX::TestExecution;

namespace SettingsModelUnitTests
{
    class ConnectorPolicyTests
    {
        TEST_CLASS(ConnectorPolicyTests);
        TEST_METHOD(EveryActionHasReviewedAuthorization);
        TEST_METHOD(RequiredArgumentsCannotBeMissingOrMismatched);
        TEST_METHOD(ExecutableOverridesAndNestedChildrenAreDenied);
        TEST_METHOD(NamedCommandTreesPreflightEveryDescendant);
        TEST_METHOD(FixedProfileRejectsTransportAndShaderOverrides);
        TEST_METHOD(ActionCatalogRejectsInjectedExecutablesAndKeepsUnbinding);
        TEST_METHOD(OnlyExplicitHttpSchemesAreAllowed);
        TEST_METHOD(DefaultCloseChordClosesTabAndHonorsUserOverrides);
    };

    void ConnectorPolicyTests::DefaultCloseChordClosesTabAndHonorsUserOverrides()
    {
        const winrt::Microsoft::Terminal::Control::KeyChord chord{true,false,true,false,'W',0};
        const auto settings = Model::CascadiaSettings::LoadDefaults();
        const auto map = settings.GlobalSettings().ActionMap();
        const auto command = map.GetActionByKeyChord(chord);
        VERIFY_IS_NOT_NULL(command);
        VERIFY_ARE_EQUAL(Model::ShortcutAction::CloseTab, command.ActionAndArgs().Action());
        VERIFY_IS_TRUE(Policy::IsAllowed(command));
        VERIFY_IS_FALSE(Policy::IsAllowed(winrt::make<Impl::ActionAndArgs>(Model::ShortcutAction::ClosePane)));

        const auto implementation = winrt::get_self<Impl::ActionMap>(map);
        implementation->LayerJson(JsonTestClass::VerifyParseSucceeded(R"([{"command":"paste","keys":"ctrl+shift+w"}])"), Model::OriginTag::User);
        VERIFY_ARE_EQUAL(Model::ShortcutAction::PasteText, map.GetActionByKeyChord(chord).ActionAndArgs().Action());
        implementation->LayerJson(JsonTestClass::VerifyParseSucceeded(R"([{"command":null,"keys":"ctrl+shift+w"}])"), Model::OriginTag::User);
        VERIFY_IS_NULL(map.GetActionByKeyChord(chord));
        VERIFY_IS_TRUE(implementation->IsKeyChordExplicitlyUnbound(chord));
    }

    void ConnectorPolicyTests::OnlyExplicitHttpSchemesAreAllowed()
    {
        VERIFY_IS_TRUE(Policy::IsAllowedUriScheme(L"http"));
        VERIFY_IS_TRUE(Policy::IsAllowedUriScheme(L"https"));
        for (const auto scheme : {L"file", L"shell", L"ms-settings", L"javascript", L"data", L"ftp", L"mailto", L"", L"http:evil"})
            VERIFY_IS_FALSE(Policy::IsAllowedUriScheme(scheme));
    }

    void ConnectorPolicyTests::EveryActionHasReviewedAuthorization()
    {
        using A = Model::ShortcutAction;
        // Literal reviewed expectations, deliberately independent of policy logic.
        const std::pair<A, bool> reviewed[]{
            {A::CopyText,true}, {A::PasteText,true}, {A::OpenNewTabDropdown,true},
            {A::DuplicateTab,true}, {A::NewTab,true}, {A::CloseWindow,true},
            {A::CloseTab,true}, {A::ClosePane,false}, {A::NextTab,true},
            {A::PrevTab,true}, {A::SendInput,true}, {A::SplitPane,false},
            {A::ToggleSplitOrientation,false}, {A::TogglePaneZoom,false},
            {A::SwitchToTab,true}, {A::AdjustFontSize,true}, {A::ResetFontSize,true},
            {A::ScrollUp,true}, {A::ScrollDown,true}, {A::ScrollUpPage,true},
            {A::ScrollDownPage,true}, {A::ScrollToTop,true}, {A::ScrollToBottom,true},
            {A::ScrollToMark,true}, {A::AddMark,true}, {A::ClearMark,true},
            {A::ClearAllMarks,true}, {A::ResizePane,false}, {A::MoveFocus,false},
            {A::MovePane,false}, {A::SwapPane,false}, {A::Find,true},
            {A::ToggleShaderEffects,true}, {A::ToggleFocusMode,true},
            {A::ToggleFullscreen,true}, {A::ToggleAlwaysOnTop,true},
            {A::OpenSettings,true}, {A::SetFocusMode,true}, {A::SetFullScreen,true},
            {A::SetMaximized,true}, {A::SetColorScheme,true}, {A::SetTabColor,true},
            {A::OpenTabColorPicker,true}, {A::RenameTab,true}, {A::OpenTabRenamer,true},
            {A::ExecuteCommandline,false}, {A::ToggleCommandPalette,true},
            {A::CloseOtherTabs,true}, {A::CloseTabsAfter,true}, {A::TabSearch,true},
            {A::MoveTab,true}, {A::BreakIntoDebugger,false},
            {A::TogglePaneReadOnly,true}, {A::EnablePaneReadOnly,true},
            {A::DisablePaneReadOnly,true}, {A::FindMatch,true}, {A::NewWindow,false},
            {A::IdentifyWindow,true}, {A::IdentifyWindows,true}, {A::RenameWindow,true},
            {A::OpenWindowRenamer,true}, {A::DisplayWorkingDirectory,false},
            {A::SearchForText,false}, {A::GlobalSummon,false}, {A::QuakeMode,false},
            {A::FocusPane,false}, {A::OpenSystemMenu,true}, {A::ExportBuffer,true},
            {A::ClearBuffer,true}, {A::MultipleActions,true}, {A::Quit,true},
            {A::AdjustOpacity,true}, {A::RestoreLastClosed,false}, {A::SelectAll,true},
            {A::SelectCommand,true}, {A::SelectOutput,true}, {A::MarkMode,true},
            {A::ToggleBlockSelection,true}, {A::SwitchSelectionEndpoint,true},
            {A::Suggestions,false}, {A::ColorSelection,true}, {A::ShowContextMenu,true},
            {A::ExpandSelectionToWord,true}, {A::CloseOtherPanes,false},
            {A::RestartConnection,false}, {A::ToggleBroadcastInput,false},
            {A::OpenScratchpad,false}, {A::OpenAbout,true}, {A::QuickFix,false},
            {A::OpenCWD,false}, {A::SaveSnippet,false}, {A::Invalid,false}
        };
        const A universe[]{
#define ON_ALL_ACTIONS(action) A::action,
            ALL_SHORTCUT_ACTIONS
            INTERNAL_SHORTCUT_ACTIONS
#undef ON_ALL_ACTIONS
            A::Invalid
        };
        VERIFY_ARE_EQUAL(std::size(universe), std::size(reviewed));
        for (const auto action : universe)
        {
            const auto row = std::find_if(std::begin(reviewed), std::end(reviewed), [=](const auto& value) { return value.first == action; });
            VERIFY_IS_TRUE(row != std::end(reviewed));
            VERIFY_ARE_EQUAL(1, std::count_if(std::begin(reviewed), std::end(reviewed), [=](const auto& value) { return value.first == action; }));
            auto value = winrt::make<Impl::ActionAndArgs>(action);
            // These real parsers reject absent required fields; use typed placeholders.
            if (action == A::SendInput) {
                auto typed = winrt::make_self<Impl::SendInputArgs>(); typed->Input(L"example");
                value = winrt::make<Impl::ActionAndArgs>(action, *typed);
            }
            if (action == A::SetColorScheme) {
                auto typed = winrt::make_self<Impl::SetColorSchemeArgs>(); typed->SchemeName(L"Campbell");
                value = winrt::make<Impl::ActionAndArgs>(action, *typed);
            }
            if (action == A::FindMatch) {
                auto typed = winrt::make_self<Impl::FindMatchArgs>(); typed->Direction(Model::FindMatchDirection::Next);
                value = winrt::make<Impl::ActionAndArgs>(action, *typed);
            }
            if (action == A::MoveTab) {
                auto typed = winrt::make_self<Impl::MoveTabArgs>(); typed->Direction(Model::MoveTabDirection::Forward);
                value = winrt::make<Impl::ActionAndArgs>(action, *typed);
            }
            if (action == A::MultipleActions)
                value.Args().as<Model::MultipleActionsArgs>().Actions(winrt::single_threaded_vector<Model::ActionAndArgs>({winrt::make<Impl::ActionAndArgs>(A::PasteText)}));
            VERIFY_ARE_EQUAL(row->second, Policy::IsAllowed(value));
        }
        VERIFY_IS_FALSE(Policy::IsAllowed(winrt::make<Impl::ActionAndArgs>(static_cast<A>(0x7fffffff), nullptr)));
        VERIFY_IS_FALSE(Policy::IsAllowed(Model::ActionAndArgs{nullptr}));
    }

    void ConnectorPolicyTests::ActionCatalogRejectsInjectedExecutablesAndKeepsUnbinding()
    {
        const auto json = JsonTestClass::VerifyParseSucceeded(R"([
            {"name":"safe","id":"test.safe","command":"paste","keys":"ctrl+a"},
            {"name":"denied","id":"test.denied","command":{"action":"newTab","commandline":"cmd.exe"},"keys":"ctrl+b"},
            {"name":"mixed","commands":[
                {"name":"first","command":"paste"},
                {"name":"second","command":{"action":"wt","commandline":"cmd.exe"}}
            ]},
            {"name":"unbind","command":null,"keys":"ctrl+a"}
        ])");
        const auto map = Impl::ActionMap::FromJson(json, Model::OriginTag::User);
        VERIFY_IS_NOT_NULL(map->GetActionByID(L"test.safe"));
        VERIFY_IS_NULL(map->GetActionByID(L"test.denied"));
        VERIFY_IS_FALSE(map->NameMap().HasKey(L"mixed"));
        VERIFY_IS_TRUE(map->IsKeyChordExplicitlyUnbound(winrt::Microsoft::Terminal::Control::KeyChord{true,false,false,false,'A',0}));
        const auto available = map->AvailableActions();
        VERIFY_IS_TRUE(available.Size() != 0);
        for (const auto& item : available)
        {
            VERIFY_IS_TRUE(Policy::IsAllowed(item.Value()));
            VERIFY_IS_FALSE(item.Value().Action() == Model::ShortcutAction::RestartConnection);
        }
    }

    void ConnectorPolicyTests::RequiredArgumentsCannotBeMissingOrMismatched()
    {
        using A = Model::ShortcutAction;
        VERIFY_IS_FALSE(Policy::IsAllowed(winrt::make<Impl::ActionAndArgs>(A::SendInput, nullptr)));
        VERIFY_IS_FALSE(Policy::IsAllowed(winrt::make<Impl::ActionAndArgs>(A::SendInput, winrt::make<Impl::OpenSettingsArgs>())));
        auto args = winrt::make<Impl::SendInputArgs>();
        winrt::get_self<Impl::SendInputArgs>(args)->Input(L"allowed\r");
        VERIFY_IS_TRUE(Policy::IsAllowed(winrt::make<Impl::ActionAndArgs>(A::SendInput, args)));
        VERIFY_IS_FALSE(Policy::IsAllowed(winrt::make<Impl::ActionAndArgs>(A::PasteText, args)));
    }

    void ConnectorPolicyTests::NamedCommandTreesPreflightEveryDescendant()
    {
        const auto safe = winrt::make_self<Impl::Command>();
        safe->Name(L"safe");
        safe->ActionAndArgs(winrt::make<Impl::ActionAndArgs>(Model::ShortcutAction::PasteText));
        auto parent = winrt::make_self<Impl::Command>();
        parent->Name(L"parent");
        auto children = winrt::single_threaded_vector<Model::Command>({*safe});
        parent->NestedCommands(children.GetView());
        VERIFY_IS_TRUE(Policy::IsAllowed(*parent));
        const auto denied = winrt::make_self<Impl::Command>();
        denied->Name(L"denied");
        auto args = winrt::make_self<Impl::ExecuteCommandlineArgs>();
        args->Commandline(L"cmd.exe");
        denied->ActionAndArgs(winrt::make<Impl::ActionAndArgs>(Model::ShortcutAction::ExecuteCommandline, *args));
        children.Append(*denied);
        parent->NestedCommands(children.GetView());
        VERIFY_IS_FALSE(Policy::IsAllowed(*parent));
        VERIFY_IS_FALSE(Policy::IsAllowed(*denied));
        children.Clear();
        children.Append(*parent);
        safe->NestedCommands(children.GetView());
        children.Clear();
        children.Append(*safe);
        parent->NestedCommands(children.GetView());
        const auto breakCycle = wil::scope_exit([&] {
            children.Clear(); safe->NestedCommands(children.GetView()); parent->NestedCommands(children.GetView());
        });
        VERIFY_IS_FALSE(Policy::IsAllowed(*parent));
    }

    void ConnectorPolicyTests::FixedProfileRejectsTransportAndShaderOverrides()
    {
        const auto fixed = winrt::make<Impl::Profile>(winrt::guid{L"{976d1c7d-7a49-4e5a-9471-f818a1bb7900}"});
        fixed.Name(L"Connector Shell");
        fixed.Commandline(L"");
        fixed.StartingDirectory(L"");
        fixed.ReloadEnvironmentVariables(false);
        fixed.AllowVtClipboardWrite(false);
        VERIFY_IS_TRUE(Policy::IsFixedProfile(fixed));
        fixed.Commandline(L"cmd.exe");
        VERIFY_IS_FALSE(Policy::IsFixedProfile(fixed));
        fixed.Commandline(L"");
        fixed.Source(L"Windows.Terminal.Wsl");
        VERIFY_IS_FALSE(Policy::IsFixedProfile(fixed));
        fixed.Source(L"");
        fixed.Elevate(true);
        VERIFY_IS_FALSE(Policy::IsFixedProfile(fixed));
        fixed.Elevate(false);
        fixed.AllowVtClipboardWrite(true);
        VERIFY_IS_FALSE(Policy::IsFixedProfile(fixed));
        fixed.AllowVtClipboardWrite(false);
        const auto environment = winrt::single_threaded_map<winrt::hstring,winrt::hstring>();
        environment.Insert(L"COMSPEC", L"cmd.exe");
        fixed.EnvironmentVariables(environment);
        VERIFY_IS_FALSE(Policy::IsFixedProfile(fixed));
        fixed.EnvironmentVariables(nullptr);
        fixed.DefaultAppearance().PixelShaderPath(winrt::make<Impl::MediaResource>(L"C:\\unreviewed.hlsl"));
        VERIFY_IS_FALSE(Policy::IsFixedProfile(fixed));
        fixed.DefaultAppearance().PixelShaderPath(Impl::MediaResource::Empty());
        VERIFY_IS_TRUE(Policy::IsFixedProfile(fixed));
        fixed.Name(L"Windows PowerShell");
        VERIFY_IS_FALSE(Policy::IsFixedProfile(fixed));
    }

    void ConnectorPolicyTests::ExecutableOverridesAndNestedChildrenAreDenied()
    {
        using A = Model::ShortcutAction;
        auto action = winrt::make<Impl::ActionAndArgs>(A::NewTab);
        VERIFY_IS_TRUE(Policy::IsAllowed(action));
        auto terminal = action.Args().as<Model::NewTabArgs>().ContentArgs().as<Model::NewTerminalArgs>();
        terminal.Commandline(L"cmd.exe");
        VERIFY_IS_FALSE(Policy::IsAllowed(action));
        terminal.Commandline(L"");
        terminal.ContentId(123);
        VERIFY_IS_FALSE(Policy::IsAllowed(action));
        terminal.ContentId(0);
        terminal.Profile(L"Windows PowerShell");
        VERIFY_IS_FALSE(Policy::IsAllowed(action));
        terminal.Profile(L"Connector Shell");
        VERIFY_IS_TRUE(Policy::IsAllowed(action));

        auto children = winrt::single_threaded_vector<Model::ActionAndArgs>({winrt::make<Impl::ActionAndArgs>(A::PasteText), action});
        auto args = winrt::make<Impl::MultipleActionsArgs>();
        args.Actions(children);
        auto aggregate = winrt::make<Impl::ActionAndArgs>(A::MultipleActions, args);
        VERIFY_IS_TRUE(Policy::IsAllowed(aggregate));
        children.Append(winrt::make<Impl::ActionAndArgs>(A::ExecuteCommandline));
        VERIFY_IS_FALSE(Policy::IsAllowed(aggregate));

        auto settings = winrt::make<Impl::ActionAndArgs>(A::OpenSettings);
        for (const auto target : {Model::SettingsTarget::DefaultsFile, Model::SettingsTarget::AllFiles, Model::SettingsTarget::Directory, static_cast<Model::SettingsTarget>(999)})
        {
            winrt::get_self<Impl::OpenSettingsArgs>(settings.Args().as<Model::OpenSettingsArgs>())->Target(target);
            VERIFY_IS_FALSE(Policy::IsAllowed(settings));
        }
        auto exportAction = winrt::make<Impl::ActionAndArgs>(A::ExportBuffer);
        winrt::get_self<Impl::ExportBufferArgs>(exportAction.Args().as<Model::ExportBufferArgs>())->Path(L"C:\\capture.txt");
        VERIFY_IS_FALSE(Policy::IsAllowed(exportAction));
    }
}
