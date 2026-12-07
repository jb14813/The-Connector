// Copyright (c) The Connector contributors.
// Licensed under the MIT license.
#pragma once

#include <algorithm>
#include <memory>
#include <utility>
#include <vector>
#include <wil/resource.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.System.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.UI.Core.h>
#include <winrt/Windows.UI.Text.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Controls.Primitives.h>
#include <winrt/Windows.UI.Xaml.Input.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <winrt/Windows.UI.Xaml.Automation.h>
#include <wil/cppwinrt.h>
#include <wil/cppwinrt_helpers.h>

namespace winrt::TerminalApp::implementation
{
    // Editable controls stay in the desktop island's main input tree. A
    // ContentDialog popup can receive key events without receiving text input.
    inline Windows::Foundation::IAsyncOperation<Windows::UI::Xaml::Controls::ContentDialogResult>
        ShowSavedCommandsEditor(Windows::UI::Xaml::Controls::Grid host,
                                hstring title,
                                Windows::UI::Xaml::UIElement content)
    {
        namespace Xaml = Windows::UI::Xaml;
        namespace Controls = Xaml::Controls;
        using Result = Controls::ContentDialogResult;
        const auto dispatcher = host.Dispatcher();
        struct Completion
        {
            wil::unique_event done{wil::EventOptions::ManualReset};
            Result result{Result::None};
            void Finish(Result value)
            {
                if (!done.is_signaled()) { result = value; done.SetEvent(); }
            }
        };
        const auto completion = std::make_shared<Completion>();
        const auto previousFocus = Xaml::Input::FocusManager::GetFocusedElement(host.XamlRoot()).try_as<Controls::Control>();
        Controls::Grid overlay;
        overlay.Name(L"SavedCommandsEditor");
        overlay.Background(Xaml::Media::SolidColorBrush{Windows::UI::Color{96, 0, 0, 0}});
        Controls::Grid::SetRowSpan(overlay, std::max(1, static_cast<int>(host.RowDefinitions().Size())));
        Controls::Grid::SetColumnSpan(overlay, std::max(1, static_cast<int>(host.ColumnDefinitions().Size())));

        Controls::Border surface;
        surface.HorizontalAlignment(Xaml::HorizontalAlignment::Center);
        surface.VerticalAlignment(Xaml::VerticalAlignment::Center);
        surface.MaxWidth(520);
        surface.MinWidth(300);
        surface.Margin({24, 24, 24, 24});
        surface.Padding({24, 24, 24, 24});
        surface.CornerRadius({8, 8, 8, 8});
        const auto dark = host.ActualTheme() == Xaml::ElementTheme::Dark;
        surface.Background(Xaml::Media::SolidColorBrush{dark ? Windows::UI::Color{255, 32, 32, 32} : Windows::UI::Color{255, 249, 249, 249}});
        Controls::StackPanel panel;
        panel.TabFocusNavigation(Xaml::Input::KeyboardNavigationMode::Cycle);
        Xaml::Automation::AutomationProperties::SetName(panel, title);
        Controls::TextBlock heading;
        heading.Text(title);
        heading.FontSize(20);
        heading.FontWeight(Windows::UI::Text::FontWeights::SemiBold());
        heading.Margin({0, 0, 0, 16});
        panel.Children().Append(heading);
        Controls::ScrollViewer scroller;
        scroller.HorizontalScrollBarVisibility(Controls::ScrollBarVisibility::Disabled);
        scroller.VerticalScrollBarVisibility(Controls::ScrollBarVisibility::Auto);
        scroller.MaxHeight(std::max(80.0, host.ActualHeight() - 200));
        scroller.Content(content);
        panel.Children().Append(scroller);
        Controls::StackPanel buttons;
        buttons.Orientation(Controls::Orientation::Horizontal);
        buttons.HorizontalAlignment(Xaml::HorizontalAlignment::Right);
        buttons.Margin({0, 24, 0, 0});
        Controls::Button save, cancel;
        save.Content(box_value(L"Save"));
        cancel.Content(box_value(L"Cancel"));
        save.MinWidth(100);
        cancel.MinWidth(100);
        cancel.Margin({8, 0, 0, 0});
        save.Click([completion](auto&&, auto&&) { completion->Finish(Result::Primary); });
        cancel.Click([completion](auto&&, auto&&) { completion->Finish(Result::None); });
        buttons.Children().Append(save);
        buttons.Children().Append(cancel);
        panel.Children().Append(buttons);
        surface.Child(panel);
        overlay.Children().Append(surface);
        overlay.KeyDown([completion](auto&&, const Xaml::Input::KeyRoutedEventArgs& args) {
            if (args.Key() == Windows::System::VirtualKey::Escape) { args.Handled(true); completion->Finish(Result::None); }
        });
        auto unloaded = host.Unloaded(auto_revoke, [completion](auto&&, auto&&) { completion->Finish(Result::None); });
        std::vector<std::pair<Xaml::UIElement, bool>> siblings;
        for (const auto& sibling : host.Children())
        {
            siblings.emplace_back(sibling, sibling.IsHitTestVisible());
            sibling.IsHitTestVisible(false);
        }
        const auto cleanup = wil::scope_exit([&]() noexcept {
            try {
            uint32_t index{};
            if (host.Children().IndexOf(overlay, index)) host.Children().RemoveAt(index);
            scroller.Content(nullptr);
            for (const auto& [sibling, hitTest] : siblings) sibling.IsHitTestVisible(hitTest);
            if (previousFocus && host.IsLoaded()) previousFocus.Focus(Xaml::FocusState::Programmatic);
            } catch (...) { }
        });
        host.Children().Append(overlay);
        const auto first = content.try_as<Controls::Panel>();
        auto loaded = overlay.Loaded(auto_revoke, [first](auto&&, auto&&) {
            if (first && first.Children().Size())
                if (const auto field = first.Children().GetAt(0).try_as<Controls::Control>()) field.Focus(Xaml::FocusState::Programmatic);
        });
        co_await resume_on_signal(completion->done.get());
        co_await wil::resume_foreground(dispatcher);
        co_return completion->result;
    }
}
