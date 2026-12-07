#pragma once

#include <winrt/Microsoft.Terminal.Settings.Model.h>
#include <cmath>

// One stateless compiled capability boundary shared by model, editor and dispatch.
namespace Microsoft::Terminal::ConnectorPolicy
{
    namespace Model = winrt::Microsoft::Terminal::Settings::Model;
    inline constexpr winrt::guid FixedProfileGuid{0x976d1c7d, 0x7a49, 0x4e5a, {0x94, 0x71, 0xf8, 0x18, 0xa1, 0xbb, 0x79, 0x00}};
    inline constexpr std::wstring_view FixedProfileName{L"Connector Shell"};

    inline bool IsAllowedUriScheme(const std::wstring_view scheme) noexcept
    {
        return scheme == L"http" || scheme == L"https";
    }

    inline bool IsAllowedSettingsPage(const std::wstring_view page) noexcept
    {
        return page == L"GlobalAppearance_Nav" || page == L"Interaction_Nav" ||
            page == L"Rendering_Nav" || page == L"ColorSchemes_Nav" || page == L"Actions_Nav";
    }

    inline bool IsAllowedContent(const Model::INewContentArgs& content)
    {
        if (!content) return true; // Default fixed-profile request.
        const auto args = content.try_as<Model::NewTerminalArgs>();
        if (!args || !args.Type().empty() || !args.Commandline().empty() ||
            !args.StartingDirectory().empty() || args.AppendCommandLine() ||
            args.SessionId() != winrt::guid{} || args.ContentId() != 0 ||
            (args.Elevate() && args.Elevate().Value()) ||
            (args.ReloadEnvironmentVariables() && args.ReloadEnvironmentVariables().Value()) ||
            (args.ProfileIndex() && args.ProfileIndex().Value() != 0)) return false;
        const auto profile = args.Profile();
        return profile.empty() || profile == FixedProfileName ||
               profile == L"{976d1c7d-7a49-4e5a-9471-f818a1bb7900}" ||
               profile == L"976d1c7d-7a49-4e5a-9471-f818a1bb7900";
    }

    namespace detail
    {
        inline bool ActionAllowed(const Model::ActionAndArgs& value, size_t depth, size_t& remaining)
        {
            if (!value || depth > 64 || remaining == 0) return false;
            --remaining;
            const auto args = value.Args();
            using A = Model::ShortcutAction;
            switch (value.Action())
            {
            case A::NewTab: {
                const auto typed = args.try_as<Model::NewTabArgs>();
                return typed && IsAllowedContent(typed.ContentArgs());
            }
            case A::SendInput: {
                const auto typed = args.try_as<Model::SendInputArgs>();
                return typed && !typed.Input().empty();
            }
            case A::OpenSettings: {
                const auto typed = args.try_as<Model::OpenSettingsArgs>();
                return typed && (typed.Target() == Model::SettingsTarget::SettingsUI || typed.Target() == Model::SettingsTarget::SettingsFile);
            }
            case A::ToggleCommandPalette: {
                const auto typed = args.try_as<Model::ToggleCommandPaletteArgs>();
                return typed && typed.LaunchMode() == Model::CommandPaletteLaunchMode::Action;
            }
            case A::ExportBuffer: {
                const auto typed = args.try_as<Model::ExportBufferArgs>();
                return typed && typed.Path().empty();
            }
            case A::MoveTab: {
                const auto typed = args.try_as<Model::MoveTabArgs>();
                // Cross-window routing is enabled only by Task6's validated transfer.
                return typed && typed.Window().empty() &&
                    (typed.Direction() == Model::MoveTabDirection::Forward || typed.Direction() == Model::MoveTabDirection::Backward);
            }
            case A::SetColorScheme: {
                const auto typed = args.try_as<Model::SetColorSchemeArgs>();
                return typed && !typed.SchemeName().empty();
            }
            case A::FindMatch: {
                const auto typed = args.try_as<Model::FindMatchArgs>();
                return typed && (typed.Direction() == Model::FindMatchDirection::Next || typed.Direction() == Model::FindMatchDirection::Previous);
            }
            case A::AdjustFontSize: {
                const auto typed = args.try_as<Model::AdjustFontSizeArgs>();
                return typed && std::isfinite(typed.Delta());
            }
            case A::MultipleActions: {
                const auto typed = args.try_as<Model::MultipleActionsArgs>();
                if (!typed || !typed.Actions() || typed.Actions().Size() == 0) return false;
                for (const auto& child : typed.Actions())
                    if (!ActionAllowed(child, depth + 1, remaining)) return false;
                return true;
            }
#define CONNECTOR_TYPED_ACTION(name) case A::name: return static_cast<bool>(args.try_as<Model::name##Args>());
            CONNECTOR_TYPED_ACTION(CopyText)
            CONNECTOR_TYPED_ACTION(CloseTab)
            CONNECTOR_TYPED_ACTION(NextTab)
            CONNECTOR_TYPED_ACTION(PrevTab)
            CONNECTOR_TYPED_ACTION(SwitchToTab)
            CONNECTOR_TYPED_ACTION(ScrollUp)
            CONNECTOR_TYPED_ACTION(ScrollDown)
            CONNECTOR_TYPED_ACTION(ScrollToMark)
            CONNECTOR_TYPED_ACTION(AddMark)
            CONNECTOR_TYPED_ACTION(SetFocusMode)
            CONNECTOR_TYPED_ACTION(SetFullScreen)
            CONNECTOR_TYPED_ACTION(SetMaximized)
            CONNECTOR_TYPED_ACTION(SetTabColor)
            CONNECTOR_TYPED_ACTION(RenameTab)
            CONNECTOR_TYPED_ACTION(CloseOtherTabs)
            CONNECTOR_TYPED_ACTION(CloseTabsAfter)
            CONNECTOR_TYPED_ACTION(RenameWindow)
            CONNECTOR_TYPED_ACTION(ClearBuffer)
            CONNECTOR_TYPED_ACTION(AdjustOpacity)
            CONNECTOR_TYPED_ACTION(SelectCommand)
            CONNECTOR_TYPED_ACTION(SelectOutput)
            CONNECTOR_TYPED_ACTION(ColorSelection)
#undef CONNECTOR_TYPED_ACTION
            case A::PasteText: case A::OpenNewTabDropdown: case A::DuplicateTab:
            case A::CloseWindow: case A::ResetFontSize: case A::ScrollUpPage:
            case A::ScrollDownPage: case A::ScrollToTop: case A::ScrollToBottom:
            case A::ClearMark: case A::ClearAllMarks: case A::Find:
            case A::ToggleShaderEffects: case A::ToggleFocusMode: case A::ToggleFullscreen:
            case A::ToggleAlwaysOnTop: case A::OpenTabColorPicker: case A::OpenTabRenamer:
            case A::TabSearch: case A::TogglePaneReadOnly: case A::EnablePaneReadOnly:
            case A::DisablePaneReadOnly: case A::IdentifyWindow: case A::IdentifyWindows:
            case A::OpenWindowRenamer: case A::OpenSystemMenu: case A::Quit:
            case A::SelectAll: case A::MarkMode: case A::ToggleBlockSelection:
            case A::SwitchSelectionEndpoint: case A::ShowContextMenu:
            case A::ExpandSelectionToWord: case A::OpenAbout:
                return !args;
            default:
                return false;
            }
        }
    }

    inline bool IsAllowed(const Model::ActionAndArgs& value) noexcept
    {
        try { size_t remaining = 4096; return detail::ActionAllowed(value, 0, remaining); }
        catch (...) { return false; }
    }
    namespace detail
    {
        inline bool CommandAllowed(const Model::Command& command, size_t depth, size_t& remaining)
        {
            if (!command || depth > 64 || remaining == 0) return false;
            --remaining;
            const auto children = command.NestedCommands();
            if (children && children.Size() != 0)
            {
                // Upstream nested menus carry a default Invalid action; only their
                // descendants execute. A non-default parent action is checked too.
                const auto action = command.ActionAndArgs();
                if (action && action.Action() != Model::ShortcutAction::Invalid &&
                    !ActionAllowed(action, depth + 1, remaining)) return false;
                for (const auto& child : children)
                    if (!CommandAllowed(child.Value(), depth + 1, remaining)) return false;
                return true;
            }
            return ActionAllowed(command.ActionAndArgs(), depth + 1, remaining);
        }

        inline bool EmptyResource(const Model::IMediaResource& resource)
        {
            return !resource || (resource.Path().empty() && resource.Resolved().empty());
        }

        inline bool NoCustomShader(const Model::IAppearanceConfig& appearance)
        {
            return !appearance || (EmptyResource(appearance.PixelShaderPath()) && EmptyResource(appearance.PixelShaderImagePath()));
        }
    }

    inline bool IsAllowed(const Model::Command& value) noexcept
    {
        try { size_t remaining = 4096; return detail::CommandAllowed(value, 0, remaining); }
        catch (...) { return false; }
    }

    inline bool IsFixedProfile(const Model::Profile& profile) noexcept
    {
        try
        {
            return profile && profile.Guid() == FixedProfileGuid && profile.Name() == FixedProfileName &&
                profile.Source().empty() && profile.ConnectionType() == winrt::guid{} &&
                profile.Commandline().empty() && profile.StartingDirectory().empty() &&
                !profile.Hidden() && !profile.Deleted() && !profile.Orphaned() && !profile.Elevate() &&
                !profile.ReloadEnvironmentVariables() && !profile.AllowVtClipboardWrite() &&
                (!profile.EnvironmentVariables() || profile.EnvironmentVariables().Size() == 0) &&
                detail::NoCustomShader(profile.DefaultAppearance()) && detail::NoCustomShader(profile.UnfocusedAppearance());
        }
        catch (...) { return false; }
    }
}
