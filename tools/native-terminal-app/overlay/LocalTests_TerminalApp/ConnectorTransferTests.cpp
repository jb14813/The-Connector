// Copyright (c) The Connector contributors.
// Licensed under the MIT license.

#include "pch.h"
#include "../TerminalApp/TerminalPage.h"
#include "../TerminalApp/ContentManager.h"
#include "../TerminalApp/TerminalSettingsCache.h"
#include "../TerminalApp/TerminalPaneContent.h"
#include "../TerminalApp/Pane.h"
#include "../TerminalApp/TerminalWindow.h"
#include "../TerminalApp/ConnectorSavedCommandsPane.h"
#include "../TerminalSettingsModel/ConnectorPolicy.h"
#include "CppWinrtTailored.h"
#include <CoreWindow.h>
#include <cmath>
#include <functional>
#include <mutex>
#include <winrt/Windows.Graphics.Imaging.h>
#include <winrt/Windows.Storage.h>
#include <winrt/Windows.Storage.Streams.h>
#include <winrt/Windows.UI.Xaml.Automation.Peers.h>
#include <winrt/Windows.UI.Xaml.Automation.Provider.h>
#include <winrt/Windows.UI.Xaml.Media.Imaging.h>
#include <dwmapi.h>

#pragma comment(lib, "user32.lib")
#pragma comment(lib, "dwmapi.lib")

using namespace WEX::TestExecution;
using namespace winrt::Windows::Foundation;
using namespace winrt::Windows::UI::Xaml;
using namespace winrt::Microsoft::Terminal::Settings::Model;
using namespace winrt::Microsoft::Terminal::TerminalConnection;

namespace TerminalAppLocalTests
{
    namespace
    {
        // Same canonical CoreWindow dispatcher as RunOnUIThread, but bounded:
        // a late callback owns its function/observations rather than stack refs.
        template<typename F>
        HRESULT OnUI(F function)
        {
            struct Completion
            {
                HRESULT result{ E_FAIL };
                wil::unique_handle done{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
            };
            const auto completion = std::make_shared<Completion>();
            if (!completion->done) return HRESULT_FROM_WIN32(GetLastError());
            const auto dispatcher = winrt::Windows::ApplicationModel::Core::CoreApplication::MainView().CoreWindow().Dispatcher();
            const auto action = dispatcher.RunAsync(winrt::Windows::UI::Core::CoreDispatcherPriority::Normal,
                [completion, function = std::move(function)]() {
                    completion->result = WEX::SafeInvoke([&]() -> bool { function(); return true; });
                });
            action.Completed([completion](auto&&, auto&&) { SetEvent(completion->done.get()); });
            const auto wait = WaitForSingleObject(completion->done.get(), 10000);
            if (wait == WAIT_TIMEOUT) return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
            if (wait != WAIT_OBJECT_0) return HRESULT_FROM_WIN32(GetLastError());
            return completion->result;
        }

        // Only the external connection is test-owned. Page, tab, content, layout,
        // manual-close dispatch and shutdown are the production implementations.
        // These counters are NOT SSH wire/owner counts or authenticated identity.
        struct ConnectionObservations
        {
            std::atomic<uint32_t> starts{ 0 };
            std::atomic<uint32_t> closes{ 0 };
            wil::unique_handle started{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
            wil::unique_handle inputWritten{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };

            void RecordInput(winrt::array_view<const char16_t> input)
            {
                const std::lock_guard lock{ _inputMutex };
                _input.append(input.begin(), input.end());
                SetEvent(inputWritten.get());
            }

            std::wstring WrittenInput()
            {
                const std::lock_guard lock{ _inputMutex };
                return _input;
            }

        private:
            std::mutex _inputMutex;
            std::wstring _input;
        };

        struct CountingConnection : winrt::implements<CountingConnection, ITerminalConnection>
        {
            explicit CountingConnection(std::shared_ptr<ConnectionObservations> observations) :
                _observations{ std::move(observations) } {}

            void Initialize(const winrt::Windows::Foundation::Collections::ValueSet&) {}
            void Start()
            {
                ++_observations->starts;
                _state = ConnectionState::Connected;
                StateChanged.raise(*this, nullptr);
                SetEvent(_observations->started.get());
            }
            void WriteInput(winrt::array_view<const char16_t> input) { _observations->RecordInput(input); }
            void Resize(uint32_t, uint32_t) {}
            void Close()
            {
                ++_observations->closes;
                _state = ConnectionState::Closed;
                // No asynchronous output producer or callback remains to drain.
            }
            winrt::guid SessionId() const noexcept { return {}; }
            ConnectionState State() const noexcept { return _state.load(); }

            til::event<TerminalOutputHandler> TerminalOutput;
            til::typed_event<ITerminalConnection, IInspectable> StateChanged;

        private:
            std::shared_ptr<ConnectionObservations> _observations;
            std::atomic<ConnectionState> _state{ ConnectionState::NotConnected };
        };

        struct PageFixture
        {
            std::shared_ptr<ConnectionObservations> observations{ std::make_shared<ConnectionObservations>() };
            winrt::TerminalApp::ContentManager manager{ nullptr };
            winrt::TerminalApp::TerminalPage projectedPage{ nullptr };
            winrt::com_ptr<winrt::TerminalApp::implementation::TerminalPage> page;
            winrt::TerminalApp::Tab tab{ nullptr };
            winrt::Microsoft::Terminal::Control::TermControl control{ nullptr };
            ITerminalConnection connection{ nullptr };
            uint64_t contentId{};
            winrt::event_token initializedToken{};
            winrt::event_token closeWindowToken{};
            bool initializedSubscribed{};
            bool closeWindowSubscribed{};
            std::atomic<uint32_t> closeWindowRequests{ 0 };
            std::atomic<HRESULT> closeResult{ E_PENDING };
            wil::unique_handle initialized{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
            wil::unique_handle closeCompleted{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
            IAsyncAction closeAction{ nullptr };
            Controls::ContentDialog savedCommandDialog{ nullptr };
            HWND gestureHost{};
            HWND previousForeground{};
        };

        template<typename T>
        T FindVisual(const DependencyObject& root, const winrt::hstring& name)
        {
            if (const auto element = root.try_as<FrameworkElement>())
            {
                bool matches = element.Name() == name || Automation::AutomationProperties::GetName(element) == name;
                if (const auto button = element.try_as<Controls::Button>())
                    matches |= winrt::unbox_value_or<winrt::hstring>(button.Content(), {}) == name;
                if (const auto text = element.try_as<Controls::TextBlock>())
                    matches |= text.Text() == name;
                if (const auto text = element.try_as<Controls::TextBox>())
                    matches |= winrt::unbox_value_or<winrt::hstring>(text.Header(), {}) == name;
                if (matches)
                    if (const auto result = element.try_as<T>()) return result;
            }
            for (int32_t i = 0; i < Media::VisualTreeHelper::GetChildrenCount(root); ++i)
                if (const auto found = FindVisual<T>(Media::VisualTreeHelper::GetChild(root, i), name)) return found;
            return nullptr;
        }

        void InvokeSavedCommandsButton(const DependencyObject& root, const winrt::hstring& name)
        {
            const auto button = FindVisual<Controls::Button>(root, name);
            VERIFY_IS_NOT_NULL(button);
            VERIFY_IS_TRUE(button.IsEnabled());
            const Automation::Peers::ButtonAutomationPeer peer{ button };
            peer.GetPattern(Automation::Peers::PatternInterface::Invoke).as<Automation::Provider::IInvokeProvider>().Invoke();
        }

        Controls::Grid SavedCommandRow(const std::shared_ptr<PageFixture>& fixture, const winrt::hstring& name)
        {
            const auto tree = FindVisual<winrt::Microsoft::UI::Xaml::Controls::TreeView>(fixture->projectedPage, L"SavedCommandsTree");
            for (const auto rootNode : tree.RootNodes())
            {
                if (FindVisual<Controls::TextBlock>(rootNode.Content().as<DependencyObject>(), name))
                    return rootNode.Content().as<Controls::Grid>();
                for (const auto child : rootNode.Children())
                    if (FindVisual<Controls::TextBlock>(child.Content().as<DependencyObject>(), name))
                        return child.Content().as<Controls::Grid>();
            }
            VERIFY_FAIL(L"The saved command row was not rendered.");
            return nullptr;
        }

        template<typename F>
        void WaitForSavedCommandsState(F predicate)
        {
            struct Completion
            {
                std::atomic<HRESULT> result{ E_PENDING };
                wil::unique_handle done{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
                DispatcherTimer timer{ nullptr };
                winrt::event_token token{};
            };
            const auto completion = std::make_shared<Completion>();
            VERIFY_SUCCEEDED(OnUI([completion, predicate = std::move(predicate)] {
                completion->timer = DispatcherTimer{};
                completion->timer.Interval(std::chrono::milliseconds{ 50 });
                const std::weak_ptr<Completion> weak{ completion };
                const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds{ 10 };
                completion->token = completion->timer.Tick([weak, predicate, deadline](auto&&, auto&&) {
                    if (const auto state = weak.lock())
                    {
                        HRESULT result = E_PENDING;
                        try
                        {
                            if (predicate()) result = S_OK;
                            else if (std::chrono::steady_clock::now() >= deadline) result = HRESULT_FROM_WIN32(ERROR_TIMEOUT);
                        }
                        catch (...) { result = winrt::to_hresult(); }
                        if (result != E_PENDING)
                        {
                            state->timer.Stop();
                            state->result = result;
                            SetEvent(state->done.get());
                        }
                    }
                });
                completion->timer.Start();
            }));
            const auto wait = WaitForSingleObject(completion->done.get(), 12000);
            VERIFY_SUCCEEDED(OnUI([completion] {
                completion->timer.Stop();
                completion->timer.Tick(completion->token);
            }));
            VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), wait);
            VERIFY_SUCCEEDED(completion->result.load());
        }

        bool IsSavedCommandHostWindow(HWND window, HWND host)
        {
            return window && host && (window == host || IsChild(host, window) ||
                                     GetAncestor(window, GA_ROOT) == GetAncestor(host, GA_ROOT));
        }

        void TypeSavedCommandField(const std::shared_ptr<PageFixture>& fixture, uint32_t index, const std::wstring& value)
        {
            HWND host{};
            Controls::TextBox field{ nullptr };
            VERIFY_SUCCEEDED(OnUI([fixture, &host] {
                winrt::check_hresult(winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread().as<ICoreWindowInterop>()->get_WindowHandle(&host));
                if (!fixture->gestureHost)
                {
                    fixture->gestureHost = host;
                    fixture->previousForeground = GetForegroundWindow();
                }
                Window::Current().Activate();
                if (IsIconic(GetAncestor(host, GA_ROOT))) ShowWindow(GetAncestor(host, GA_ROOT), SW_RESTORE);
                SetForegroundWindow(GetAncestor(host, GA_ROOT));
            }));
            WaitForSavedCommandsState([host] { return IsWindowVisible(host) && IsSavedCommandHostWindow(GetForegroundWindow(), host); });
            VERIFY_SUCCEEDED(OnUI([fixture, index, &field] {
                const auto editor = FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor");
                field = FindVisual<Controls::TextBox>(editor, index == 1 ? L"Command" : L"Name");
                if (!field && index == 0) field = FindVisual<Controls::TextBox>(editor, L"Folder name");
                VERIFY_IS_TRUE(field.IsEnabled());
                VERIFY_IS_FALSE(field.IsReadOnly());
                VERIFY_IS_TRUE(field.Focus(FocusState::Keyboard));
            }));
            VERIFY_IS_TRUE(IsSavedCommandHostWindow(GetForegroundWindow(), host));
            std::vector<INPUT> keys;
            for (const auto character : value)
            {
                const auto mapped = VkKeyScanW(character);
                VERIFY_IS_TRUE(mapped != -1);
                const auto shift = (mapped & 0x0100) != 0;
                VERIFY_ARE_EQUAL(0, mapped & 0x0600);
                const auto append = [&](WORD key, bool up) {
                    INPUT input{};
                    input.type = INPUT_KEYBOARD;
                    input.ki.wVk = key;
                    input.ki.dwFlags = up ? KEYEVENTF_KEYUP : 0;
                    keys.push_back(input);
                };
                if (shift) append(VK_SHIFT, false);
                append(static_cast<WORD>(mapped & 0xff), false);
                append(static_cast<WORD>(mapped & 0xff), true);
                if (shift) append(VK_SHIFT, true);
            }
            VERIFY_ARE_EQUAL(static_cast<UINT>(keys.size()), SendInput(static_cast<UINT>(keys.size()), keys.data(), sizeof(INPUT)));
            WaitForSavedCommandsState([field, value] { return field.Text() == value; });
            VERIFY_SUCCEEDED(OnUI([fixture] { VERIFY_IS_TRUE(fixture->observations->WrittenInput().empty()); }));
        }

        void LogSavedCommandWindow(const wchar_t* label, HWND window)
        {
            DWORD process{};
            const auto thread = GetWindowThreadProcessId(window, &process);
            wchar_t className[128]{};
            GetClassNameW(window, className, ARRAYSIZE(className));
            RECT rectangle{};
            GetWindowRect(window, &rectangle);
            DWORD cloaked{};
            const auto cloakResult = DwmGetWindowAttribute(window, DWMWA_CLOAKED, &cloaked, sizeof(cloaked));
            WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                L"Saved command gesture %s: hwnd=%p class=%s pid=%lu tid=%lu visible=%d iconic=%d cloaked=%lu (hr=%08X) rect=%ld,%ld,%ld,%ld",
                label, window, className, process, thread, IsWindowVisible(window), IsIconic(window), cloaked,
                static_cast<unsigned int>(cloakResult), rectangle.left, rectangle.top, rectangle.right, rectangle.bottom));
        }

        // Drive the actual XAML pointer route; calling the page's paste method
        // cannot prove a double click or context menu is wired to the right row.
        void SendSavedCommandGesture(const std::shared_ptr<PageFixture>& fixture, const winrt::hstring& name, bool rightClick)
        {
            const auto position = std::make_shared<Rect>();
            const auto unchanged = std::make_shared<uint32_t>();
            WaitForSavedCommandsState([fixture, name, position, unchanged] {
                const auto row = SavedCommandRow(fixture, name);
                const Automation::Peers::FrameworkElementAutomationPeer peer{ row };
                const auto bounds = peer.GetBoundingRectangle();
                if (bounds.Width > 0 && bounds.Height > 0 && bounds.X == position->X && bounds.Y == position->Y &&
                    bounds.Width == position->Width && bounds.Height == position->Height) ++*unchanged;
                else *unchanged = 0;
                *position = bounds;
                return *unchanged >= 5;
            });
            HWND host{};
            struct PointerReceipt
            {
                Controls::Grid row{ nullptr };
                UIElement page{ nullptr };
                winrt::Windows::Foundation::IInspectable released{ nullptr };
                winrt::Windows::Foundation::IInspectable doubleTapped{ nullptr };
                winrt::Windows::Foundation::IInspectable pageDoubleTapped{ nullptr };
                uint32_t releases{};
                uint32_t doubleTaps{};
            };
            const auto receipt = std::make_shared<PointerReceipt>();
            const auto removeReceipt = wil::scope_exit([receipt] {
                VERIFY_SUCCEEDED(OnUI([receipt] {
                    if (receipt->row && receipt->released)
                        receipt->row.RemoveHandler(UIElement::PointerReleasedEvent(), receipt->released);
                    if (receipt->row && receipt->doubleTapped)
                        receipt->row.RemoveHandler(UIElement::DoubleTappedEvent(), receipt->doubleTapped);
                    if (receipt->page && receipt->pageDoubleTapped)
                        receipt->page.RemoveHandler(UIElement::DoubleTappedEvent(), receipt->pageDoubleTapped);
                }));
            });
            VERIFY_SUCCEEDED(OnUI([fixture, &host] {
                winrt::check_hresult(winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread().as<ICoreWindowInterop>()->get_WindowHandle(&host));
                if (!fixture->gestureHost)
                {
                    fixture->gestureHost = host;
                    fixture->previousForeground = GetForegroundWindow();
                }
                LogSavedCommandWindow(L"host before activation", host);
                LogSavedCommandWindow(L"root before activation", GetAncestor(host, GA_ROOT));
                LogSavedCommandWindow(L"foreground before activation", GetForegroundWindow());
                Window::Current().Activate();
                const auto topWindow = GetAncestor(host, GA_ROOT);
                if (IsIconic(topWindow)) ShowWindow(topWindow, SW_RESTORE);
                const auto requested = SetForegroundWindow(topWindow);
                WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                    L"Saved command gesture activation requested on UI thread %lu: result=%d", GetCurrentThreadId(), requested));
            }));
            const auto topWindow = GetAncestor(host, GA_ROOT);
            const auto logActivation = wil::scope_exit([host] {
                LogSavedCommandWindow(L"host after activation", host);
                LogSavedCommandWindow(L"root after activation", GetAncestor(host, GA_ROOT));
                LogSavedCommandWindow(L"foreground after activation", GetForegroundWindow());
            });
            WaitForSavedCommandsState([host] { return IsWindowVisible(host) && IsSavedCommandHostWindow(GetForegroundWindow(), host); });
            // Activation can reposition the outer frame without changing the
            // peer's host-relative bounds. Settle the actual desktop geometry.
            struct StableGeometry
            {
                POINT clientOrigin{};
                RECT window{};
                uint32_t unchanged{};
            };
            const auto geometry = std::make_shared<StableGeometry>();
            WaitForSavedCommandsState([fixture, name, host, position, geometry] {
                POINT origin{};
                RECT window{};
                VERIFY_IS_TRUE(ClientToScreen(host, &origin));
                VERIFY_IS_TRUE(GetWindowRect(host, &window));
                const Automation::Peers::FrameworkElementAutomationPeer peer{ SavedCommandRow(fixture, name) };
                const auto bounds = peer.GetBoundingRectangle();
                const bool stable = origin.x == geometry->clientOrigin.x && origin.y == geometry->clientOrigin.y &&
                    EqualRect(&window, &geometry->window) && bounds.X == position->X && bounds.Y == position->Y &&
                    bounds.Width == position->Width && bounds.Height == position->Height &&
                    IsSavedCommandHostWindow(GetForegroundWindow(), host);
                geometry->unchanged = stable ? geometry->unchanged + 1 : 0;
                geometry->clientOrigin = origin;
                geometry->window = window;
                *position = bounds;
                return geometry->unchanged >= 5;
            });
            POINT screenPoint{};
            VERIFY_SUCCEEDED(OnUI([fixture, name, position, receipt, geometry, host, &screenPoint] {
                const auto row = SavedCommandRow(fixture, name);
                const auto origin = row.TransformToVisual(nullptr).TransformPoint({ 0, 0 });
                const auto contentOrigin = row.TransformToVisual(Window::Current().Content()).TransformPoint({ 0, 0 });
                const auto scale = row.XamlRoot().RasterizationScale();
                const auto coreBounds = Window::Current().CoreWindow().Bounds();
                POINT clientOrigin{};
                VERIFY_IS_TRUE(ClientToScreen(host, &clientOrigin));
                VERIFY_ARE_EQUAL(geometry->clientOrigin.x, clientOrigin.x);
                VERIFY_ARE_EQUAL(geometry->clientOrigin.y, clientOrigin.y);
                // In this CoreWindow test host the peer rectangle is rooted in
                // the XAML host, not the desktop. Convert the visual point from
                // DIPs to physical client pixels, then add the real HWND origin.
                screenPoint = { clientOrigin.x + static_cast<LONG>(std::lround((origin.X + row.ActualWidth() / 2) * scale)),
                    clientOrigin.y + static_cast<LONG>(std::lround((origin.Y + row.ActualHeight() / 2) * scale)) };
                WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                    L"Saved command gesture coordinates: peer=%.2f,%.2f,%.2f,%.2f visual=%.2f,%.2f content=%.2f,%.2f size=%.2f,%.2f core=%.2f,%.2f,%.2f,%.2f scale=%.2f dpi=%u client=%ld,%ld screen=%ld,%ld",
                    position->X, position->Y, position->Width, position->Height, origin.X, origin.Y,
                    contentOrigin.X, contentOrigin.Y, row.ActualWidth(), row.ActualHeight(),
                    coreBounds.X, coreBounds.Y, coreBounds.Width, coreBounds.Height, scale, GetDpiForWindow(host),
                    clientOrigin.x, clientOrigin.y, screenPoint.x, screenPoint.y));
                receipt->row = row;
                const std::weak_ptr<PointerReceipt> weak{ receipt };
                receipt->released = winrt::box_value(Input::PointerEventHandler{ [weak](auto&&, const Input::PointerRoutedEventArgs& args) {
                    if (const auto state = weak.lock())
                    {
                        ++state->releases;
                        const auto point = args.GetCurrentPoint(state->row).Position();
                        WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                            L"Saved command row pointer release: count=%u position=%.2f,%.2f handled=%d",
                            state->releases, point.X, point.Y, args.Handled()));
                    }
                } });
                row.AddHandler(UIElement::PointerReleasedEvent(), receipt->released, true);
                receipt->doubleTapped = winrt::box_value(Input::DoubleTappedEventHandler{ [weak](auto&&, const Input::DoubleTappedRoutedEventArgs& args) {
                    if (const auto state = weak.lock())
                    {
                        ++state->doubleTaps;
                        WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                            L"Saved command row double tap: count=%u handled=%d", state->doubleTaps, args.Handled()));
                    }
                } });
                row.AddHandler(UIElement::DoubleTappedEvent(), receipt->doubleTapped, true);
                receipt->page = fixture->projectedPage;
                receipt->pageDoubleTapped = winrt::box_value(Input::DoubleTappedEventHandler{ [](auto&&, const Input::DoubleTappedRoutedEventArgs& args) {
                    WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                        L"Saved command page double tap: handled=%d", args.Handled()));
                } });
                receipt->page.AddHandler(UIElement::DoubleTappedEvent(), receipt->pageDoubleTapped, true);
                for (DependencyObject element = row; element; element = Media::VisualTreeHelper::GetParent(element))
                {
                    if (const auto ui = element.try_as<UIElement>())
                        WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                            L"Saved command gesture ancestor: type=%s doubleTapEnabled=%d",
                            winrt::get_class_name(ui).c_str(), ui.IsDoubleTapEnabled()));
                }
            }));
            POINT originalPointer{};
            VERIFY_IS_TRUE(GetCursorPos(&originalPointer));
            const auto restorePointer = wil::scope_exit([&] { SetCursorPos(originalPointer.x, originalPointer.y); });
            const auto x = screenPoint.x;
            const auto y = screenPoint.y;
            INPUT move{};
            move.type = INPUT_MOUSE;
            move.mi.dx = MulDiv(x - GetSystemMetrics(SM_XVIRTUALSCREEN), 65535, GetSystemMetrics(SM_CXVIRTUALSCREEN) - 1);
            move.mi.dy = MulDiv(y - GetSystemMetrics(SM_YVIRTUALSCREEN), 65535, GetSystemMetrics(SM_CYVIRTUALSCREEN) - 1);
            move.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
            VERIFY_ARE_EQUAL(1u, SendInput(1, &move, sizeof(INPUT)));
            std::array<INPUT, 4> click{};
            const auto count = rightClick ? 2u : 4u;
            for (uint32_t i = 0; i < count; ++i)
            {
                click[i].type = INPUT_MOUSE;
                click[i].mi.dwFlags = rightClick ? (i % 2 == 0 ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP) :
                                                   (i % 2 == 0 ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP);
            }
            const auto target = WindowFromPoint(POINT{ x, y });
            VERIFY_IS_TRUE(target && (target == host || IsChild(host, target) || GetAncestor(target, GA_ROOT) == topWindow));
            const auto foreground = GetForegroundWindow();
            VERIFY_IS_TRUE(foreground && (foreground == host || GetAncestor(foreground, GA_ROOT) == topWindow));
            POINT currentOrigin{};
            VERIFY_IS_TRUE(ClientToScreen(host, &currentOrigin));
            VERIFY_ARE_EQUAL(geometry->clientOrigin.x, currentOrigin.x);
            VERIFY_ARE_EQUAL(geometry->clientOrigin.y, currentOrigin.y);
            const auto firstClickTime = GetTickCount64();
            VERIFY_ARE_EQUAL(2u, SendInput(2, click.data(), sizeof(INPUT)));
            if (!rightClick)
            {
                // Let XAML process the first click before sending the second,
                // while remaining inside the user's system double-click time.
                WaitForSavedCommandsState([receipt] { return receipt->releases >= 1; });
                VERIFY_IS_TRUE(GetTickCount64() - firstClickTime < GetDoubleClickTime());
                VERIFY_IS_TRUE(IsSavedCommandHostWindow(GetForegroundWindow(), host));
                VERIFY_IS_TRUE(ClientToScreen(host, &currentOrigin));
                VERIFY_ARE_EQUAL(geometry->clientOrigin.x, currentOrigin.x);
                VERIFY_ARE_EQUAL(geometry->clientOrigin.y, currentOrigin.y);
                VERIFY_ARE_EQUAL(2u, SendInput(2, click.data() + 2, sizeof(INPUT)));
            }
            // A normal-priority dispatcher callback can precede pointer input.
            // Wait for the actual intended row to receive all button releases
            // before restoring the cursor or proceeding with the assertion.
            WaitForSavedCommandsState([receipt, rightClick] { return receipt->releases >= (rightClick ? 1u : 2u); });
            if (!rightClick) WaitForSavedCommandsState([receipt] { return receipt->doubleTaps > 0; });
        }

        void InvokeSavedCommandContextAction(const std::shared_ptr<PageFixture>& fixture,
            const winrt::hstring& commandName, const winrt::hstring& action)
        {
            struct MenuState
            {
                Controls::MenuFlyout menu{ nullptr };
                winrt::event_token token{};
                bool opened{};
            };
            const auto state = std::make_shared<MenuState>();
            VERIFY_SUCCEEDED(OnUI([fixture, commandName, state] {
                state->menu = SavedCommandRow(fixture, commandName).ContextFlyout().as<Controls::MenuFlyout>();
                VERIFY_IS_NOT_NULL(state->menu);
                const std::weak_ptr<MenuState> weak{ state };
                state->token = state->menu.Opened([weak](auto&&, auto&&) { if (const auto menu = weak.lock()) menu->opened = true; });
            }));
            const auto cleanup = wil::scope_exit([state] {
                VERIFY_SUCCEEDED(OnUI([state] { state->menu.Hide(); state->menu.Opened(state->token); }));
            });
            SendSavedCommandGesture(fixture, commandName, true);
            WaitForSavedCommandsState([state] { return state->opened; });
            VERIFY_SUCCEEDED(OnUI([state, action] {
                Controls::MenuFlyoutItem selected{ nullptr };
                for (const auto entry : state->menu.Items())
                    if (const auto item = entry.try_as<Controls::MenuFlyoutItem>(); item && item.Text() == action) selected = item;
                VERIFY_IS_NOT_NULL(selected);
                VERIFY_IS_TRUE(selected.IsEnabled());
                VERIFY_IS_TRUE(selected.ActualWidth() > 0 && selected.ActualHeight() > 0);
                const Automation::Peers::MenuFlyoutItemAutomationPeer peer{ selected };
                peer.GetPattern(Automation::Peers::PatternInterface::Invoke).as<Automation::Provider::IInvokeProvider>().Invoke();
            }));
        }

        IAsyncAction VerifySavedCommandsSeamAsync(const winrt::TerminalApp::TerminalPage page)
        {
            const auto layout = FindVisual<Controls::Grid>(page, L"SavedCommandsLayout");
            const auto tabContent = FindVisual<Controls::Grid>(page, L"TabContent");
            const auto host = FindVisual<Controls::Border>(page, L"SavedCommandsHost");
            VERIFY_IS_NOT_NULL(layout);
            VERIFY_IS_NOT_NULL(tabContent);
            VERIFY_IS_NOT_NULL(host);
            VERIFY_IS_TRUE(host.ActualWidth() > 1 && host.ActualHeight() > 4);
            const auto terminalPosition = tabContent.TransformToVisual(layout).TransformPoint({0, 0});
            const auto sidebarPosition = host.TransformToVisual(layout).TransformPoint({0, 0});
            VERIFY_IS_TRUE(std::abs(terminalPosition.X + tabContent.ActualWidth() - sidebarPosition.X) < 0.5);

            // Render the host separately so a parent background cannot conceal
            // a transparent separator when the sidebar is expanded or hidden.
            Media::Imaging::RenderTargetBitmap bitmap;
            co_await bitmap.RenderAsync(host);
            VERIFY_IS_TRUE(bitmap.PixelWidth() > 1 && bitmap.PixelHeight() > 4);
            const auto pixels = co_await bitmap.GetPixelsAsync();
            winrt::com_array<uint8_t> bytes(pixels.Length());
            winrt::Windows::Storage::Streams::DataReader::FromBuffer(pixels).ReadBytes(bytes);
            const auto width = static_cast<size_t>(bitmap.PixelWidth());
            const auto height = static_cast<size_t>(bitmap.PixelHeight());
            VERIFY_IS_TRUE(bytes.size() >= width * height * 4);
            for (const auto y : {height / 4, height / 2, height * 3 / 4})
                VERIFY_ARE_EQUAL(static_cast<uint8_t>(255), bytes[static_cast<uint32_t>((y * width) * 4 + 3)]);
        }

        IAsyncAction RenderPageToPngAsync(const winrt::TerminalApp::TerminalPage page, const std::filesystem::path path, bool verifySeam)
        {
            using namespace winrt::Windows::Graphics::Imaging;
            using namespace winrt::Windows::Storage;
            page.UpdateLayout();
            if (verifySeam) co_await VerifySavedCommandsSeamAsync(page);
            Media::Imaging::RenderTargetBitmap bitmap;
            co_await bitmap.RenderAsync(page);
            VERIFY_IS_TRUE(bitmap.PixelWidth() > 0 && bitmap.PixelHeight() > 0);
            const auto pixels = co_await bitmap.GetPixelsAsync();
            winrt::com_array<uint8_t> bytes(pixels.Length());
            Streams::DataReader::FromBuffer(pixels).ReadBytes(bytes);
            const auto folder = co_await StorageFolder::GetFolderFromPathAsync(path.parent_path().wstring());
            const auto file = co_await folder.CreateFileAsync(path.filename().wstring(), CreationCollisionOption::ReplaceExisting);
            const auto stream = co_await file.OpenAsync(FileAccessMode::ReadWrite);
            const auto encoder = co_await BitmapEncoder::CreateAsync(BitmapEncoder::PngEncoderId(), stream);
            encoder.SetPixelData(BitmapPixelFormat::Bgra8, BitmapAlphaMode::Premultiplied,
                static_cast<uint32_t>(bitmap.PixelWidth()), static_cast<uint32_t>(bitmap.PixelHeight()), 96, 96, bytes);
            co_await encoder.FlushAsync();
            stream.Close();
            WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(L"Saved command visual artifact: %s", path.c_str()));
        }

        void RenderPageToPng(const std::shared_ptr<PageFixture>& fixture, const std::filesystem::path& path, bool verifySeam = false)
        {
            struct Completion
            {
                std::atomic<HRESULT> result{ E_PENDING };
                wil::unique_handle done{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
            };
            const auto completion = std::make_shared<Completion>();
            VERIFY_SUCCEEDED(OnUI([fixture, path, completion, verifySeam] {
                const auto action = RenderPageToPngAsync(fixture->projectedPage, path, verifySeam);
                action.Completed([completion](const IAsyncAction& completed, AsyncStatus) {
                    try { completed.GetResults(); completion->result = S_OK; }
                    catch (...) { completion->result = winrt::to_hresult(); }
                    SetEvent(completion->done.get());
                });
            }));
            VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(completion->done.get(), 10000));
            VERIFY_SUCCEEDED(completion->result.load());
            VERIFY_IS_TRUE(std::filesystem::file_size(path) > 0);
        }
    }

    class ConnectorTransferTests
    {
        BEGIN_TEST_CLASS(ConnectorTransferTests)
            TEST_CLASS_PROPERTY(L"RunAs", L"UAP")
            TEST_CLASS_PROPERTY(L"UAP:AppXManifest", L"TestHostAppXManifest.xml")
        END_TEST_CLASS()

        TEST_METHOD(ManualLastTabCloseRequestsWindowClose);
        TEST_METHOD(ManualLastTabClosePreservesOtherPeerConnection);
        TEST_METHOD(EmptyPeerInitializesWithoutOpeningConnection);
        TEST_METHOD(DetachAttachAndBackRetainsContentAndConnection);
        TEST_METHOD(AcknowledgedTransferRetainsSourceUntilCommit);
        TEST_METHOD(CancelBeforeAdoptionPreservesOriginalView);
        TEST_METHOD(CancelAfterAdoptionRestoresSameContent);
        TEST_METHOD(DuplicateAdoptionCannotAttachTwice);
        TEST_METHOD(ReentrantRollbackDuringInsertionRestoresSource);
        TEST_METHOD(TargetCloseDuringInsertionRestoresSource);
        TEST_METHOD(SourceCloseDuringInsertionClosesOnlyMovedContent);
        TEST_METHOD(ContextRevocationDuringInsertionRejectsLateAcknowledgment);
        TEST_METHOD(TransportInvalidationRestoresRetainedViewWithoutRestart);
        TEST_METHOD(CancelDuringCoreAttachmentRestoresSource);
        TEST_METHOD(TargetWindowCloseDuringInsertionRestoresSource);
        TEST_METHOD(SourceWindowCloseDuringInsertionRevokesContent);
        TEST_METHOD(ManualPendingSourceLastTabCloseRevokesContent);
        TEST_METHOD(ManualPendingTargetLastTabCloseRestoresSource);
        TEST_METHOD(HiddenTabRollbackPreservesIndexSelectionAndOtherChannel);
        TEST_METHOD(RemainingSettingsTabKeepsWindowUntilItsManualClose);
        TEST_METHOD(ContextRevocationDuringRollbackAttachmentClosesContent);
        TEST_METHOD(ContextRevocationDuringRollbackInsertionClosesContent);
        TEST_METHOD(CommittedMoveSurvivesSourceRemovalCallbackException);
        TEST_METHOD(CommittedMoveSurvivesSourceCloseCallbackException);
        TEST_METHOD(UntrustedContentCannotEnterProductionTransferRoute);
        TEST_METHOD(PendingMoveRejectsSecondDragBeforeDetachedProperties);
        TEST_METHOD(CapacityPrimaryOnlyAcrossPeers);
        TEST_METHOD(CapacityDeniedCommonCreation);
        TEST_METHOD(CapacityDeniedDuplicateNoRename);
        TEST_METHOD(CapacityRefusalNeverRemovesOnlyView);
        TEST_METHOD(CapacityReservedFailedNeverRetainsView);
        TEST_METHOD(CapacityFocusedRefusalUsesMru);
        TEST_METHOD(CapacityBackgroundRefusalPreservesFocus);
        TEST_METHOD(CapacityFailedInsertionClosesNewContent);
        TEST_METHOD(CapacityPartialInsertionClosesNewContent);
        TEST_METHOD(SavedCommandPastePreservesExactTextWithoutEnter);
        TEST_METHOD(SavedCommandPasteResolvesSelectedTabEachTime);
        TEST_METHOD(SavedCommandPasteRejectsDisconnectedTerminal);
        TEST_METHOD(SavedCommandPasteRejectsReadOnlyTerminal);
        TEST_METHOD(SavedCommandPasteRejectsEmptyAndControlCharacters);
        TEST_METHOD(SavedCommandPasteRejectsSettingsTab);
        TEST_METHOD(SavedCommandsSidebarRendersAndUsesNativeButtons);
        TEST_METHOD(SavedCommandsSidebarUsesRowsWithoutFooterActions);
        TEST_METHOD(SavedCommandsSidebarContextMenuPastesAndEditsTargetCommand);
        TEST_METHOD(SavedCommandsNewFolderAcceptsKeyboardAndSaves);
        TEST_METHOD(SavedCommandsNewCommandAcceptsKeyboardAndSaves);
        TEST_METHOD(SavedCommandsEditorCancelKeepsLibrary);
        TEST_METHOD(SavedCommandsEditorEscapeKeepsLibrary);
        TEST_METHOD(SavedCommandsSidebarRetainsSelectionAcrossVisibilityChanges);
        TEST_METHOD(SavedCommandsSidebarReloadsEditedSelectionWhileHidden);
        TEST_METHOD(SavedCommandsSidebarReloadsDeletedSelectionWhileHidden);
        TEST_METHOD(SavedCommandsSidebarHasOpaqueAdjacentBoundary);

    private:
        enum class MoveScenario { Commit, CancelBefore, CancelAfter, Duplicate, ReentrantRollback, TargetClose, SourceClose, Revoke, Invalidate,
                                  AttachCancel, TargetWindowClose, SourceWindowClose, HiddenCancel, RestoreAttachRevoke, RestoreInsertRevoke,
                                  CommitRemoveThrow, CommitNotifyThrow, PendingDrag };
        static void RunTransferScenario(MoveScenario scenario, bool manualWindowClose = false);
        static void CreatePage(const std::shared_ptr<PageFixture>& fixture,
                               const winrt::TerminalApp::ContentManager& manager, bool seed, bool fixedProfile = false);
        static void CleanupPage(const std::shared_ptr<PageFixture>& fixture);
        static winrt::TerminalApp::Tab SeedCapacityTab(const std::shared_ptr<PageFixture>& fixture,
            const std::shared_ptr<ConnectionObservations>& observations);
        static void RunCapacityCase(unsigned scenario);
        static void RunFailedCapacityInsertion(bool partial);
        static void WithConnectedPage(const std::function<void(const std::shared_ptr<PageFixture>&)>& test);
        static void CreateSavedCommandsPage(const std::shared_ptr<PageFixture>& fixture,
            const std::shared_ptr<std::filesystem::path>& artifactDirectory, const std::shared_ptr<std::filesystem::path>& libraryPath);
        static void WithSavedCommandsPage(const std::function<void(const std::shared_ptr<PageFixture>&,
            const std::shared_ptr<std::filesystem::path>&, const std::shared_ptr<std::filesystem::path>&)>& test);
        static void RunSavedCommandsHiddenReload(bool removeSelected);
    };

    void ConnectorTransferTests::SavedCommandsSidebarUsesRowsWithoutFooterActions()
    {
        WithSavedCommandsPage([](const auto& fixture, const auto& artifactDirectory, const auto&) {
            RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-row-actions.png");
            VERIFY_SUCCEEDED(OnUI([fixture] {
                const auto root = fixture->page->_savedCommands->Root();
                VERIFY_IS_NULL(FindVisual<Controls::Button>(root, L"Paste"));
                VERIFY_IS_NULL(FindVisual<Controls::Button>(root, L"Edit"));
                const auto tree = FindVisual<winrt::Microsoft::UI::Xaml::Controls::TreeView>(root, L"SavedCommandsTree");
                const auto folder = tree.RootNodes().GetAt(0);
                const auto child = folder.Children().GetAt(0);
                const auto command = tree.RootNodes().GetAt(2);
                const auto folderItem = tree.ContainerFromNode(folder);
                const auto chevron = FindVisual<Controls::TextBlock>(folderItem, L"ExpandedGlyph");
                const auto rootIcon = FindVisual<Controls::FontIcon>(command.Content().as<DependencyObject>(), L"SavedRootCommandIcon");
                const auto childIcon = FindVisual<Controls::FontIcon>(child.Content().as<DependencyObject>(), L"SavedCommandIcon");
                const auto folderIcon = FindVisual<Controls::FontIcon>(folder.Content().as<DependencyObject>(), L"SavedCommandFolderIcon");
                VERIFY_IS_NOT_NULL(chevron);
                VERIFY_IS_NOT_NULL(rootIcon);
                VERIFY_IS_NOT_NULL(childIcon);
                VERIFY_IS_NOT_NULL(folderIcon);
                const auto rootX = rootIcon.TransformToVisual(tree).TransformPoint({0, 0}).X;
                const auto chevronX = chevron.TransformToVisual(tree).TransformPoint({0, 0}).X;
                const auto folderX = folderIcon.TransformToVisual(tree).TransformPoint({0, 0}).X;
                const auto childX = childIcon.TransformToVisual(tree).TransformPoint({0, 0}).X;
                VERIFY_IS_TRUE(std::abs(rootX - chevronX) < 1.0);
                VERIFY_IS_TRUE(childX > folderX && folderX > rootX);
                const auto treeBottom = tree.TransformToVisual(root).TransformPoint({0, 0}).Y + tree.ActualHeight();
                VERIFY_IS_TRUE(root.ActualHeight() - treeBottom <= 8.0);
                VERIFY_IS_TRUE(fixture->control.ActualWidth() >= 320);
                VERIFY_ARE_EQUAL(std::wstring{}, fixture->observations->WrittenInput());
            }));
        });
    }

    void ConnectorTransferTests::SavedCommandsSidebarRendersAndUsesNativeButtons()
    {
        namespace Saved = ::Microsoft::Terminal::SavedCommands;
        const auto fixture = std::make_shared<PageFixture>();
        const auto artifactDirectory = std::make_shared<std::filesystem::path>();
        const auto libraryPath = std::make_shared<std::filesystem::path>();
        const auto cleanup = wil::scope_exit([fixture, libraryPath]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([fixture] { Window::Current().Content(nullptr); CleanupPage(fixture); })); }
            catch (...) { WEX::Logging::Log::Error(L"Saved command visual fixture cleanup failed."); }
            if (!libraryPath->empty()) { std::error_code ignored; std::filesystem::remove(*libraryPath, ignored); }
        });
        VERIFY_SUCCEEDED(OnUI([fixture, artifactDirectory, libraryPath] { CreateSavedCommandsPage(fixture, artifactDirectory, libraryPath); }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->initialized.get(), 10000));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->observations->started.get(), 10000));
        RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-light.png");
        VERIFY_SUCCEEDED(OnUI([fixture] {
            const auto root = fixture->page->_savedCommands->Root();
            VERIFY_ARE_EQUAL(ElementTheme::Light, root.ActualTheme());
            VERIFY_IS_TRUE(root.ActualWidth() >= 299 && root.ActualWidth() <= 301);
            VERIFY_IS_TRUE(fixture->control.ActualWidth() >= 320 && fixture->control.ActualHeight() > 0);
            const auto tree = FindVisual<winrt::Microsoft::UI::Xaml::Controls::TreeView>(root, L"SavedCommandsTree");
            VERIFY_IS_NOT_NULL(tree);
            VERIFY_ARE_EQUAL(4u, tree.RootNodes().Size());
            VERIFY_ARE_EQUAL(2u, tree.RootNodes().GetAt(0).Children().Size());
            VERIFY_ARE_EQUAL(1u, tree.RootNodes().GetAt(1).Children().Size());
            VERIFY_ARE_EQUAL(0u, tree.RootNodes().GetAt(2).Children().Size());
            VERIFY_ARE_EQUAL(0u, tree.RootNodes().GetAt(3).Children().Size());
            VERIFY_IS_NOT_NULL(FindVisual<Controls::TextBlock>(tree.RootNodes().GetAt(2).Content().as<DependencyObject>(), L"Uptime"));
            VERIFY_IS_NOT_NULL(FindVisual<Controls::TextBlock>(tree.RootNodes().GetAt(3).Content().as<DependencyObject>(), L"Memory usage"));
            VERIFY_IS_NULL(FindVisual<Controls::TextBlock>(tree, L"Ungrouped"));
            // Inspect realized text, not node data: the default TreeView template
            // stringifies a row UIElement instead of presenting its contents.
            for (const auto label : { L"System checks", L"Kernel version", L"Disk space", L"Uptime", L"Memory usage" })
            {
                const auto text = FindVisual<Controls::TextBlock>(tree, label);
                VERIFY_IS_NOT_NULL(text);
                VERIFY_IS_TRUE(text.ActualWidth() > 0 && text.ActualHeight() > 0);
            }
            const auto folderRow = tree.RootNodes().GetAt(1).Content().as<Controls::Grid>();
            const auto commandRow = tree.RootNodes().GetAt(1).Children().GetAt(0).Content().as<Controls::Grid>();
            const auto preview = FindVisual<Controls::TextBlock>(commandRow, L"SavedCommandPreview");
            const auto name = FindVisual<Controls::TextBlock>(commandRow, L"Review a longer command before pasting into the remote shell");
            VERIFY_IS_NOT_NULL(preview);
            VERIFY_IS_NOT_NULL(name);
            VERIFY_IS_TRUE(preview.IsTextTrimmed());
            VERIFY_IS_TRUE(name.IsTextTrimmed());
            VERIFY_IS_TRUE(preview.ActualWidth() > 0 && preview.ActualWidth() < root.ActualWidth());
            VERIFY_IS_TRUE(commandRow.ActualHeight() > folderRow.ActualHeight());
            VERIFY_IS_TRUE(commandRow.ActualHeight() < 44);
            const auto folderItem = tree.ContainerFromNode(tree.RootNodes().GetAt(1)).as<winrt::Microsoft::UI::Xaml::Controls::TreeViewItem>();
            const auto commandItem = tree.ContainerFromNode(tree.RootNodes().GetAt(1).Children().GetAt(0)).as<winrt::Microsoft::UI::Xaml::Controls::TreeViewItem>();
            VERIFY_IS_NOT_NULL(folderItem);
            VERIFY_IS_NOT_NULL(commandItem);
            VERIFY_IS_TRUE(commandItem.ActualHeight() < 44);
            VERIFY_IS_TRUE(folderItem.ActualHeight() < commandItem.ActualHeight());
            VERIFY_IS_NULL(FindVisual<Controls::TextBlock>(folderRow, L"SavedCommandPreview"));
            const auto previewPosition = preview.TransformToVisual(commandRow).TransformPoint({0, 0});
            const auto namePosition = name.TransformToVisual(commandRow).TransformPoint({0, 0});
            VERIFY_IS_TRUE(previewPosition.Y > namePosition.Y);
            VERIFY_ARE_EQUAL(winrt::hstring{ L"echo review-before-enter-and-keep-the-entire-command-intact-even-when-the-preview-is-truncated" }, preview.Text());
            tree.SelectedNode(tree.RootNodes().GetAt(2));
            fixture->page->_savedCommands->RefreshState();
        }));
        SendSavedCommandGesture(fixture, L"Uptime", false);
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->observations->inputWritten.get(), 10000));
        VERIFY_ARE_EQUAL(std::wstring{ L"uptime" }, fixture->observations->WrittenInput());
        VERIFY_SUCCEEDED(OnUI([fixture] { fixture->projectedPage.RequestedTheme(ElementTheme::Dark); }));
        RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-dark.png");
        VERIFY_SUCCEEDED(OnUI([fixture] {
            VERIFY_ARE_EQUAL(ElementTheme::Dark, fixture->page->_savedCommands->Root().ActualTheme());
            InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"Hide saved commands");
        }));
        RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-collapsed.png");
        VERIFY_SUCCEEDED(OnUI([fixture, libraryPath] {
            VERIFY_IS_FALSE(Saved::Store{ *libraryPath }.Load().visible);
            VERIFY_IS_TRUE(fixture->page->_savedCommands->Root().ActualWidth() <= 37);
            VERIFY_IS_TRUE(fixture->control.ActualWidth() >= 320);
            InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"Show saved commands");
        }));
        RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-restored.png");
        VERIFY_SUCCEEDED(OnUI([fixture, libraryPath] {
            VERIFY_IS_TRUE(Saved::Store{ *libraryPath }.Load().visible);
            VERIFY_IS_TRUE(fixture->page->_savedCommands->Root().ActualWidth() >= 299);
            fixture->projectedPage.Width(480);
        }));
        RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-narrow.png");
        VERIFY_SUCCEEDED(OnUI([fixture, libraryPath] {
            VERIFY_IS_TRUE(Saved::Store{ *libraryPath }.Load().visible);
            VERIFY_IS_TRUE(fixture->page->_savedCommands->Root().ActualWidth() <= 37);
            VERIFY_IS_TRUE(fixture->control.ActualWidth() >= 320 && fixture->control.ActualHeight() > 0);
            VERIFY_ARE_EQUAL(std::wstring{ L"uptime" }, fixture->observations->WrittenInput());
            fixture->projectedPage.Width(900);
        }));
    }

    void ConnectorTransferTests::SavedCommandsSidebarContextMenuPastesAndEditsTargetCommand()
    {
        namespace Saved = ::Microsoft::Terminal::SavedCommands;
        WithSavedCommandsPage([](const auto& fixture, const auto& artifactDirectory, const auto& libraryPath) {
            VERIFY_SUCCEEDED(OnUI([fixture] {
                const auto tree = FindVisual<winrt::Microsoft::UI::Xaml::Controls::TreeView>(fixture->projectedPage, L"SavedCommandsTree");
                tree.SelectedNode(tree.RootNodes().GetAt(0).Children().GetAt(0));
            }));
            InvokeSavedCommandContextAction(fixture, L"Memory usage", L"Paste");
            WaitForSavedCommandsState([fixture] { return fixture->observations->WrittenInput() == L"free -h"; });
            VERIFY_SUCCEEDED(OnUI([fixture] {
                const auto tree = FindVisual<winrt::Microsoft::UI::Xaml::Controls::TreeView>(fixture->projectedPage, L"SavedCommandsTree");
                VERIFY_IS_TRUE(tree.SelectedNode() == tree.RootNodes().GetAt(3));
                VERIFY_ARE_EQUAL(std::wstring{ L"free -h" }, fixture->observations->WrittenInput());
                tree.SelectedNode(tree.RootNodes().GetAt(0).Children().GetAt(0));
            }));
            InvokeSavedCommandContextAction(fixture, L"Memory usage", L"Edit");
            WaitForSavedCommandsState([fixture] {
                return FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor") != nullptr;
            });
            RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-context-edit.png");
            VERIFY_SUCCEEDED(OnUI([fixture] {
                const auto dialog = FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor");
                VERIFY_IS_NOT_NULL(FindVisual<Controls::TextBlock>(dialog, L"Edit saved command"));
                const auto name = FindVisual<Controls::TextBox>(dialog, L"Name");
                const auto command = FindVisual<Controls::TextBox>(dialog, L"Command");
                VERIFY_IS_NOT_NULL(name);
                VERIFY_IS_NOT_NULL(command);
                VERIFY_ARE_EQUAL(winrt::hstring{ L"Memory usage" }, name.Text());
                VERIFY_ARE_EQUAL(winrt::hstring{ L"free -h" }, command.Text());
                name.Text(L"Memory usage edited");
                command.Text(L"printf '%s' 'review before Enter'");
                InvokeSavedCommandsButton(dialog, L"Save");
            }));
            WaitForSavedCommandsState([fixture, libraryPath] {
                const auto library = Saved::Store{ *libraryPath }.Load();
                return !FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor") && library.ungrouped.size() == 2 &&
                       library.ungrouped.at(1).id == "memory" && library.ungrouped.at(1).name == "Memory usage edited" &&
                       library.ungrouped.at(1).text == "printf '%s' 'review before Enter'";
            });
            RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-context-edited.png");
            VERIFY_SUCCEEDED(OnUI([fixture, libraryPath] {
                const auto library = Saved::Store{ *libraryPath }.Load();
                VERIFY_ARE_EQUAL(std::string{ "uname -a" }, library.groups.at(0).commands.at(0).text);
                VERIFY_ARE_EQUAL(std::string{ "uptime" }, library.ungrouped.at(0).text);
                VERIFY_ARE_EQUAL(std::wstring{ L"free -h" }, fixture->observations->WrittenInput());
                VERIFY_IS_NULL(FindVisual<Controls::Button>(fixture->projectedPage, L"Paste"));
                VERIFY_IS_NULL(FindVisual<Controls::Button>(fixture->projectedPage, L"Edit"));
                VERIFY_IS_NOT_NULL(FindVisual<Controls::TextBlock>(fixture->projectedPage, L"Memory usage edited"));
            }));
        });
    }

    void ConnectorTransferTests::SavedCommandsNewFolderAcceptsKeyboardAndSaves()
    {
        namespace Saved = ::Microsoft::Terminal::SavedCommands;
        WithSavedCommandsPage([](const auto& fixture, const auto&, const auto& libraryPath) {
            VERIFY_SUCCEEDED(OnUI([fixture] { InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"New folder"); }));
            WaitForSavedCommandsState([fixture] { return FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor") != nullptr; });
            TypeSavedCommandField(fixture, 0, L"Typed folder");
            VERIFY_SUCCEEDED(OnUI([fixture] { InvokeSavedCommandsButton(FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor"), L"Save"); }));
            WaitForSavedCommandsState([fixture, libraryPath] {
                const auto library = Saved::Store{ *libraryPath }.Load();
                return !FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor") && std::any_of(library.groups.begin(), library.groups.end(), [](const auto& group) { return group.name == "Typed folder"; });
            });
        });
    }

    void ConnectorTransferTests::SavedCommandsNewCommandAcceptsKeyboardAndSaves()
    {
        namespace Saved = ::Microsoft::Terminal::SavedCommands;
        WithSavedCommandsPage([](const auto& fixture, const auto&, const auto& libraryPath) {
            VERIFY_SUCCEEDED(OnUI([fixture] { InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"Add command"); }));
            WaitForSavedCommandsState([fixture] { return FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor") != nullptr; });
            TypeSavedCommandField(fixture, 0, L"Typed command");
            TypeSavedCommandField(fixture, 1, L"printf hello");
            VERIFY_SUCCEEDED(OnUI([fixture] { InvokeSavedCommandsButton(FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor"), L"Save"); }));
            WaitForSavedCommandsState([fixture, libraryPath] {
                const auto library = Saved::Store{ *libraryPath }.Load();
                return !FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor") && std::any_of(library.ungrouped.begin(), library.ungrouped.end(), [](const auto& command) { return command.name == "Typed command" && command.text == "printf hello"; });
            });
        });
    }

    void ConnectorTransferTests::SavedCommandsEditorCancelKeepsLibrary()
    {
        namespace Saved = ::Microsoft::Terminal::SavedCommands;
        WithSavedCommandsPage([](const auto& fixture, const auto& artifactDirectory, const auto& libraryPath) {
            const auto before = Saved::Store{ *libraryPath }.Load().revision;
            VERIFY_SUCCEEDED(OnUI([fixture] { InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"Add command"); }));
            WaitForSavedCommandsState([fixture] { return FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor") != nullptr; });
            TypeSavedCommandField(fixture, 0, L"Discard this");
            TypeSavedCommandField(fixture, 1, L"printf unused");
            RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-editor.png");
            VERIFY_SUCCEEDED(OnUI([fixture] { InvokeSavedCommandsButton(FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor"), L"Cancel"); }));
            WaitForSavedCommandsState([fixture] { return !FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor"); });
            VERIFY_ARE_EQUAL(before, Saved::Store{ *libraryPath }.Load().revision);
            VERIFY_SUCCEEDED(OnUI([fixture] {
                VERIFY_IS_FALSE(fixture->page->_savedCommands->IsEditing());
                VERIFY_IS_TRUE(fixture->page->_savedCommands->Root().IsHitTestVisible());
                VERIFY_IS_TRUE(fixture->observations->WrittenInput().empty());
            }));
        });
    }

    void ConnectorTransferTests::SavedCommandsEditorEscapeKeepsLibrary()
    {
        namespace Saved = ::Microsoft::Terminal::SavedCommands;
        WithSavedCommandsPage([](const auto& fixture, const auto&, const auto& libraryPath) {
            const auto before = Saved::Store{ *libraryPath }.Load().revision;
            VERIFY_SUCCEEDED(OnUI([fixture] { InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"New folder"); }));
            WaitForSavedCommandsState([fixture] { return FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor") != nullptr; });
            TypeSavedCommandField(fixture, 0, L"Discard folder");
            std::array<INPUT, 2> escape{};
            for (auto& input : escape) { input.type = INPUT_KEYBOARD; input.ki.wVk = VK_ESCAPE; }
            escape[1].ki.dwFlags = KEYEVENTF_KEYUP;
            VERIFY_ARE_EQUAL(2u, SendInput(2, escape.data(), sizeof(INPUT)));
            WaitForSavedCommandsState([fixture] { return !FindVisual<Controls::Grid>(fixture->projectedPage, L"SavedCommandsEditor"); });
            VERIFY_ARE_EQUAL(before, Saved::Store{ *libraryPath }.Load().revision);
            VERIFY_SUCCEEDED(OnUI([fixture] { VERIFY_IS_TRUE(fixture->observations->WrittenInput().empty()); }));
        });
    }

    void ConnectorTransferTests::SavedCommandsSidebarRetainsSelectionAcrossVisibilityChanges()
    {
        namespace Saved = ::Microsoft::Terminal::SavedCommands;
        WithSavedCommandsPage([](const auto& fixture, const auto& artifactDirectory, const auto& libraryPath) {
            RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-lifecycle-initial.png");
            // Keep only weak identities across a toggle: a strong test-owned node
            // would mask WinUI's use-after-free when clearing the old selection.
            using Tree = winrt::Microsoft::UI::Xaml::Controls::TreeView;
            using Node = winrt::Microsoft::UI::Xaml::Controls::TreeViewNode;
            const auto selectedIdentity = std::make_shared<winrt::weak_ref<Node>>();
            for (uint32_t cycle = 0; cycle < 6; ++cycle)
            {
                VERIFY_SUCCEEDED(OnUI([fixture, selectedIdentity, cycle] {
                    const auto tree = FindVisual<Tree>(fixture->page->_savedCommands->Root(), L"SavedCommandsTree");
                    const auto node = cycle % 3 == 0 ? tree.RootNodes().GetAt(0) :
                        cycle % 3 == 1 ? tree.RootNodes().GetAt(0).Children().GetAt(0) : tree.RootNodes().GetAt(2);
                    tree.SelectedNode(node);
                    *selectedIdentity = winrt::make_weak(node);
                    const auto container = tree.ContainerFromNode(node).as<Controls::Control>();
                    VERIFY_IS_NOT_NULL(container);
                    VERIFY_IS_TRUE(container.Focus(FocusState::Keyboard));
                }));
                VERIFY_SUCCEEDED(OnUI([fixture] {
                    InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"Hide saved commands");
                }));
                RenderPageToPng(fixture, *artifactDirectory / (L"saved-commands-repeat-hidden-" + std::to_wstring(cycle) + L".png"));
                VERIFY_SUCCEEDED(OnUI([fixture, selectedIdentity, libraryPath] {
                    const auto tree = FindVisual<Tree>(fixture->page->_savedCommands->Root(), L"SavedCommandsTree");
                    VERIFY_IS_FALSE(Saved::Store{ *libraryPath }.Load().visible);
                    VERIFY_IS_NOT_NULL(selectedIdentity->get());
                    VERIFY_IS_TRUE(tree.SelectedNode() == selectedIdentity->get());
                }));
                VERIFY_SUCCEEDED(OnUI([fixture] {
                    InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"Show saved commands");
                }));
                RenderPageToPng(fixture, *artifactDirectory / (L"saved-commands-repeat-shown-" + std::to_wstring(cycle) + L".png"));
                VERIFY_SUCCEEDED(OnUI([fixture, selectedIdentity] {
                    const auto tree = FindVisual<Tree>(fixture->page->_savedCommands->Root(), L"SavedCommandsTree");
                    VERIFY_IS_TRUE(tree.SelectedNode() == selectedIdentity->get());
                    VERIFY_IS_NOT_NULL(tree.ContainerFromNode(tree.SelectedNode()));
                    VERIFY_ARE_EQUAL(std::wstring{}, fixture->observations->WrittenInput());
                    VERIFY_ARE_EQUAL(1u, fixture->observations->starts.load());
                    VERIFY_ARE_EQUAL(0u, fixture->observations->closes.load());
                }));
            }
            VERIFY_SUCCEEDED(OnUI([fixture] { fixture->projectedPage.Width(480); }));
            RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-lifecycle-narrow.png");
            VERIFY_SUCCEEDED(OnUI([fixture, selectedIdentity] {
                const auto tree = FindVisual<Tree>(fixture->page->_savedCommands->Root(), L"SavedCommandsTree");
                VERIFY_IS_TRUE(tree.SelectedNode() == selectedIdentity->get());
                VERIFY_IS_TRUE(fixture->page->_savedCommands->Root().ActualWidth() <= 37);
                fixture->projectedPage.Width(900);
            }));
            RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-lifecycle-wide.png");
            VERIFY_SUCCEEDED(OnUI([fixture, selectedIdentity] {
                const auto tree = FindVisual<Tree>(fixture->page->_savedCommands->Root(), L"SavedCommandsTree");
                VERIFY_IS_TRUE(tree.SelectedNode() == selectedIdentity->get());
                VERIFY_IS_TRUE(fixture->page->_savedCommands->Root().ActualWidth() >= 299);
            }));
        });
    }

    void ConnectorTransferTests::SavedCommandsSidebarReloadsEditedSelectionWhileHidden()
    {
        RunSavedCommandsHiddenReload(false);
    }

    void ConnectorTransferTests::SavedCommandsSidebarReloadsDeletedSelectionWhileHidden()
    {
        RunSavedCommandsHiddenReload(true);
    }

    void ConnectorTransferTests::RunSavedCommandsHiddenReload(bool removeSelected)
    {
        namespace Saved = ::Microsoft::Terminal::SavedCommands;
        using Tree = winrt::Microsoft::UI::Xaml::Controls::TreeView;
        WithSavedCommandsPage([removeSelected](const auto& fixture, const auto& artifactDirectory, const auto& libraryPath) {
            const auto artifactName = removeSelected ? L"saved-commands-peer-delete" : L"saved-commands-peer-edit";
            RenderPageToPng(fixture, *artifactDirectory / (std::wstring{ artifactName } + L"-initial.png"));
            VERIFY_SUCCEEDED(OnUI([fixture] {
                const auto tree = FindVisual<Tree>(fixture->page->_savedCommands->Root(), L"SavedCommandsTree");
                tree.SelectedNode(tree.RootNodes().GetAt(0).Children().GetAt(0));
            }));
            VERIFY_SUCCEEDED(OnUI([fixture] {
                InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"Hide saved commands");
            }));
            RenderPageToPng(fixture, *artifactDirectory / (std::wstring{ artifactName } + L"-hidden.png"));
            // A separate production Store represents another window. Wait for
            // the real refresh timer while hidden; do not call Reload directly.
            VERIFY_SUCCEEDED(OnUI([libraryPath, removeSelected] {
                Saved::Store peer{ *libraryPath };
                auto library = peer.Load();
                if (removeSelected)
                    library.groups[0].commands.erase(library.groups[0].commands.begin());
                else
                {
                    library.groups[0].commands[0].name = "Kernel version from peer";
                    library.groups[0].commands[0].text = "uname -r";
                }
                peer.Save(library);
            }));
            WaitForSavedCommandsState([fixture, removeSelected] {
                const auto tree = FindVisual<Tree>(fixture->page->_savedCommands->Root(), L"SavedCommandsTree");
                if (removeSelected) return tree.RootNodes().GetAt(0).Children().Size() == 1;
                const auto row = tree.RootNodes().GetAt(0).Children().GetAt(0).Content().as<DependencyObject>();
                return FindVisual<Controls::TextBlock>(row, L"Kernel version from peer") != nullptr;
            });
            VERIFY_SUCCEEDED(OnUI([fixture, removeSelected] {
                const auto tree = FindVisual<Tree>(fixture->page->_savedCommands->Root(), L"SavedCommandsTree");
                if (removeSelected) VERIFY_IS_NULL(tree.SelectedNode());
                else VERIFY_IS_TRUE(tree.SelectedNode() == tree.RootNodes().GetAt(0).Children().GetAt(0));
                InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"Show saved commands");
            }));
            RenderPageToPng(fixture, *artifactDirectory / (std::wstring{ artifactName } + L"-restored.png"));
            VERIFY_SUCCEEDED(OnUI([fixture, removeSelected] {
                const auto root = fixture->page->_savedCommands->Root();
                if (removeSelected)
                {
                    VERIFY_IS_NULL(FindVisual<Controls::TextBlock>(root, L"Kernel version"));
                    VERIFY_IS_NULL(FindVisual<Controls::Button>(root, L"Paste"));
                    VERIFY_IS_NULL(FindVisual<Controls::Button>(root, L"Edit"));
                    VERIFY_ARE_EQUAL(std::wstring{}, fixture->observations->WrittenInput());
                }
                else
                {
                    VERIFY_IS_NOT_NULL(FindVisual<Controls::TextBlock>(root, L"Kernel version from peer"));
                    VERIFY_IS_NOT_NULL(FindVisual<Controls::TextBlock>(root, L"uname -r"));
                }
                VERIFY_ARE_EQUAL(1u, fixture->observations->starts.load());
                VERIFY_ARE_EQUAL(0u, fixture->observations->closes.load());
            }));
            if (!removeSelected)
            {
                InvokeSavedCommandContextAction(fixture, L"Kernel version from peer", L"Paste");
                WaitForSavedCommandsState([fixture] { return fixture->observations->WrittenInput() == L"uname -r"; });
            }
        });
    }
    void ConnectorTransferTests::SavedCommandsSidebarHasOpaqueAdjacentBoundary()
    {
        const auto fixture = std::make_shared<PageFixture>();
        const auto artifactDirectory = std::make_shared<std::filesystem::path>();
        const auto libraryPath = std::make_shared<std::filesystem::path>();
        const auto cleanup = wil::scope_exit([fixture, libraryPath]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([fixture] { Window::Current().Content(nullptr); CleanupPage(fixture); })); }
            catch (...) { WEX::Logging::Log::Error(L"Saved command seam fixture cleanup failed."); }
            if (!libraryPath->empty()) { std::error_code ignored; std::filesystem::remove(*libraryPath, ignored); }
        });
        VERIFY_SUCCEEDED(OnUI([fixture, artifactDirectory, libraryPath] { CreateSavedCommandsPage(fixture, artifactDirectory, libraryPath); }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->initialized.get(), 10000));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->observations->started.get(), 10000));
        RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-seam-light.png", true);
        VERIFY_SUCCEEDED(OnUI([fixture] { fixture->projectedPage.RequestedTheme(ElementTheme::Dark); }));
        RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-seam-dark.png", true);
        VERIFY_SUCCEEDED(OnUI([fixture] { InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"Hide saved commands"); }));
        RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-seam-hidden.png", true);
        VERIFY_SUCCEEDED(OnUI([fixture] { InvokeSavedCommandsButton(fixture->page->_savedCommands->Root(), L"Show saved commands"); }));
        RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-seam-restored.png", true);
        VERIFY_SUCCEEDED(OnUI([fixture] { fixture->projectedPage.Width(480); }));
        RenderPageToPng(fixture, *artifactDirectory / L"saved-commands-seam-narrow.png", true);
    }

    void ConnectorTransferTests::CreateSavedCommandsPage(const std::shared_ptr<PageFixture>& fixture,
        const std::shared_ptr<std::filesystem::path>& artifactDirectory, const std::shared_ptr<std::filesystem::path>& libraryPath)
    {
        namespace Saved = ::Microsoft::Terminal::SavedCommands;
        wchar_t testArtifactRoot[32768]{};
        const auto rootLength = GetEnvironmentVariableW(L"THECONNECTOR_NATIVE_TEST_ARTIFACT_ROOT", testArtifactRoot, ARRAYSIZE(testArtifactRoot));
        VERIFY_IS_TRUE(rootLength > 0 && rootLength < ARRAYSIZE(testArtifactRoot));
        const auto canonicalRoot = std::filesystem::canonical(testArtifactRoot);
        *artifactDirectory = canonicalRoot / L"ConnectorSavedCommandsVisual";
        std::filesystem::create_directories(*artifactDirectory);
        VERIFY_IS_TRUE(std::filesystem::canonical(*artifactDirectory).parent_path() == canonicalRoot);
        GUID id{};
        winrt::check_hresult(CoCreateGuid(&id));
        *libraryPath = *artifactDirectory / (std::wstring{ L"library-" } + winrt::to_hstring(winrt::guid{ id }).c_str() + L".json");
        Saved::Library library;
        library.width = 300;
        library.groups = {
            { "system", "System checks", true, { { "kernel", "Kernel version", "uname -a" }, { "disk", "Disk space", "df -h" } } },
            { "review", "Review before running", true, { { "review-command", "Review a longer command before pasting into the remote shell", "echo review-before-enter-and-keep-the-entire-command-intact-even-when-the-preview-is-truncated" } } }
        };
        library.ungrouped = { { "uptime", "Uptime", "uptime" }, { "memory", "Memory usage", "free -h" } };
        Saved::Store{ *libraryPath }.Save(library);

        CreatePage(fixture, winrt::make<winrt::TerminalApp::implementation::ContentManager>(), true);
        const auto weak = fixture->page->get_weak();
        fixture->page->_savedCommands = std::make_shared<winrt::TerminalApp::implementation::ConnectorSavedCommandsPane>(*libraryPath,
            [weak](const winrt::hstring& text) { const auto page = weak.get(); return page && page->_PasteSavedCommand(text); },
            [weak] { const auto page = weak.get(); return page && page->_CanPasteSavedCommand(); },
            [weakFixture = std::weak_ptr<PageFixture>{ fixture }](Controls::ContentDialog dialog) -> IAsyncOperation<Controls::ContentDialogResult> {
                if (const auto owner = weakFixture.lock())
                {
                    dialog.XamlRoot(owner->projectedPage.XamlRoot());
                    dialog.RequestedTheme(owner->projectedPage.ActualTheme());
                    owner->savedCommandDialog = dialog;
                    const auto reset = wil::scope_exit([owner] { owner->savedCommandDialog = nullptr; });
                    co_return co_await dialog.ShowAsync();
                }
                co_return Controls::ContentDialogResult::None;
            });
        fixture->page->_savedCommands->Initialize();
        fixture->page->SavedCommandsHost().Child(fixture->page->_savedCommands->Root());
        fixture->projectedPage.Width(900);
        fixture->projectedPage.Height(550);
        fixture->projectedPage.RequestedTheme(ElementTheme::Light);
        Window::Current().Content(fixture->projectedPage);
        Window::Current().Activate();
    }

    void ConnectorTransferTests::WithSavedCommandsPage(const std::function<void(const std::shared_ptr<PageFixture>&,
        const std::shared_ptr<std::filesystem::path>&, const std::shared_ptr<std::filesystem::path>&)>& test)
    {
        const auto fixture = std::make_shared<PageFixture>();
        const auto artifactDirectory = std::make_shared<std::filesystem::path>();
        const auto libraryPath = std::make_shared<std::filesystem::path>();
        const auto cleanup = wil::scope_exit([fixture, libraryPath]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([fixture] { Window::Current().Content(nullptr); CleanupPage(fixture); })); }
            catch (...) { WEX::Logging::Log::Error(L"Saved command lifecycle fixture cleanup failed."); }
            if (!libraryPath->empty()) { std::error_code ignored; std::filesystem::remove(*libraryPath, ignored); }
        });
        VERIFY_SUCCEEDED(OnUI([fixture, artifactDirectory, libraryPath] { CreateSavedCommandsPage(fixture, artifactDirectory, libraryPath); }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->initialized.get(), 10000));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->observations->started.get(), 10000));
        test(fixture, artifactDirectory, libraryPath);
    }

    void ConnectorTransferTests::WithConnectedPage(
        const std::function<void(const std::shared_ptr<PageFixture>&)>& test)
    {
        const auto fixture = std::make_shared<PageFixture>();
        const auto cleanup = wil::scope_exit([fixture]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([fixture] { Window::Current().Content(nullptr); CleanupPage(fixture); })); }
            catch (...) { WEX::Logging::Log::Error(L"Saved command fixture cleanup failed."); }
        });
        VERIFY_SUCCEEDED(OnUI([fixture] {
            CreatePage(fixture, winrt::make<winrt::TerminalApp::implementation::ContentManager>(), true);
            Window::Current().Content(fixture->projectedPage);
            Window::Current().Activate();
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->initialized.get(), 10000));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->observations->started.get(), 10000));
        test(fixture);
    }

    void ConnectorTransferTests::SavedCommandPastePreservesExactTextWithoutEnter()
    {
        WithConnectedPage([](const auto& fixture) {
            VERIFY_SUCCEEDED(OnUI([fixture] {
                VERIFY_IS_TRUE(fixture->page->_CanPasteSavedCommand());
                VERIFY_IS_TRUE(fixture->observations->WrittenInput().empty());
                // Leading/trailing spaces, quoting and Unicode are command text,
                // not reasons to rewrite it. An appended CR/LF would execute it.
                VERIFY_IS_TRUE(fixture->page->_PasteSavedCommand(L"  printf '%s' \"caf\u00e9\"  "));
                VERIFY_ARE_EQUAL(std::wstring{ L"  printf '%s' \"caf\u00e9\"  " }, fixture->observations->WrittenInput());
            }));
        });
    }

    void ConnectorTransferTests::SavedCommandPasteResolvesSelectedTabEachTime()
    {
        WithConnectedPage([](const auto& fixture) {
            const auto other = std::make_shared<ConnectionObservations>();
            VERIFY_SUCCEEDED(OnUI([fixture, other] {
                SeedCapacityTab(fixture, other);
            }));
            VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(other->started.get(), 10000));
            VERIFY_SUCCEEDED(OnUI([fixture, other] {
                const auto secondTab = fixture->page->_tabs.GetAt(1);
                fixture->page->_UpdatedSelectedTab(fixture->tab);
                fixture->page->_tabView.SelectedItem(fixture->tab.TabViewItem());
                VERIFY_IS_TRUE(fixture->page->_PasteSavedCommand(L"first-tab"));
                VERIFY_ARE_EQUAL(std::wstring{ L"first-tab" }, fixture->observations->WrittenInput());
                VERIFY_IS_TRUE(other->WrittenInput().empty());

                fixture->page->_UpdatedSelectedTab(secondTab);
                fixture->page->_tabView.SelectedItem(secondTab.TabViewItem());
                VERIFY_IS_TRUE(fixture->page->_PasteSavedCommand(L"second-tab"));
                VERIFY_ARE_EQUAL(std::wstring{ L"first-tab" }, fixture->observations->WrittenInput());
                VERIFY_ARE_EQUAL(std::wstring{ L"second-tab" }, other->WrittenInput());

                fixture->page->_UpdatedSelectedTab(fixture->tab);
                fixture->page->_tabView.SelectedItem(fixture->tab.TabViewItem());
                VERIFY_IS_TRUE(fixture->page->_PasteSavedCommand(L"-again"));
                VERIFY_ARE_EQUAL(std::wstring{ L"first-tab-again" }, fixture->observations->WrittenInput());
                VERIFY_ARE_EQUAL(std::wstring{ L"second-tab" }, other->WrittenInput());
            }));
        });
    }

    void ConnectorTransferTests::SavedCommandPasteRejectsDisconnectedTerminal()
    {
        WithConnectedPage([](const auto& fixture) {
            VERIFY_SUCCEEDED(OnUI([fixture] {
                VERIFY_IS_TRUE(fixture->page->_CanPasteSavedCommand());
                fixture->connection.Close();
                VERIFY_ARE_EQUAL(ConnectionState::Closed, fixture->control.ConnectionState());
                VERIFY_IS_FALSE(fixture->page->_CanPasteSavedCommand());
                VERIFY_IS_FALSE(fixture->page->_PasteSavedCommand(L"must-not-reach-closed-session"));
                VERIFY_IS_TRUE(fixture->observations->WrittenInput().empty());
            }));
        });
    }

    void ConnectorTransferTests::SavedCommandPasteRejectsReadOnlyTerminal()
    {
        WithConnectedPage([](const auto& fixture) {
            VERIFY_SUCCEEDED(OnUI([fixture] {
                fixture->control.SetReadOnly(true);
                VERIFY_IS_TRUE(fixture->control.ReadOnly());
                VERIFY_IS_FALSE(fixture->page->_CanPasteSavedCommand());
                VERIFY_IS_FALSE(fixture->page->_PasteSavedCommand(L"must-not-reach-read-only-session"));
                VERIFY_IS_TRUE(fixture->observations->WrittenInput().empty());

                fixture->control.SetReadOnly(false);
                VERIFY_IS_TRUE(fixture->page->_CanPasteSavedCommand());
                VERIFY_IS_TRUE(fixture->page->_PasteSavedCommand(L"read-only-cleared"));
                VERIFY_ARE_EQUAL(std::wstring{ L"read-only-cleared" }, fixture->observations->WrittenInput());
            }));
        });
    }

    void ConnectorTransferTests::SavedCommandPasteRejectsEmptyAndControlCharacters()
    {
        WithConnectedPage([](const auto& fixture) {
            VERIFY_SUCCEEDED(OnUI([fixture] {
                const std::wstring invalidCommands[]{
                    L"", L"echo safe\rwhoami", L"echo safe\nwhoami", L"echo safe\r\nwhoami",
                    L"echo safe\x1b[A", L"echo\twhoami", std::wstring{ L"echo\0whoami", 11 },
                    L"echo\bwhoami", L"echo\x7f" L"whoami"
                };
                VERIFY_IS_TRUE(fixture->page->_CanPasteSavedCommand());
                for (const auto& command : invalidCommands)
                {
                    VERIFY_IS_FALSE(fixture->page->_PasteSavedCommand(winrt::hstring{ command }));
                    VERIFY_IS_TRUE(fixture->observations->WrittenInput().empty());
                }
                // Reject the whole command, without sending even its safe prefix.
                VERIFY_IS_TRUE(fixture->page->_PasteSavedCommand(L"still-connected"));
                VERIFY_ARE_EQUAL(std::wstring{ L"still-connected" }, fixture->observations->WrittenInput());
            }));
        });
    }

    void ConnectorTransferTests::SavedCommandPasteRejectsSettingsTab()
    {
        WithConnectedPage([](const auto& fixture) {
            VERIFY_SUCCEEDED(OnUI([fixture] {
                VERIFY_IS_TRUE(fixture->page->_CanPasteSavedCommand());
                fixture->page->OpenSettingsUI();
                VERIFY_IS_NOT_NULL(fixture->page->_settingsTab);
                VERIFY_IS_TRUE(fixture->page->_tabView.SelectedItem() == fixture->page->_settingsTab.TabViewItem());
                VERIFY_IS_FALSE(fixture->page->_CanPasteSavedCommand());
                VERIFY_IS_FALSE(fixture->page->_PasteSavedCommand(L"must-not-reach-background-terminal"));
                VERIFY_IS_TRUE(fixture->observations->WrittenInput().empty());

                fixture->page->_UpdatedSelectedTab(fixture->tab);
                fixture->page->_tabView.SelectedItem(fixture->tab.TabViewItem());
                VERIFY_IS_TRUE(fixture->page->_CanPasteSavedCommand());
                VERIFY_IS_TRUE(fixture->page->_PasteSavedCommand(L"terminal-selected-again"));
                VERIFY_ARE_EQUAL(std::wstring{ L"terminal-selected-again" }, fixture->observations->WrittenInput());
            }));
        });
    }

    void ConnectorTransferTests::CapacityFailedInsertionClosesNewContent() { RunFailedCapacityInsertion(false); }
    void ConnectorTransferTests::CapacityPartialInsertionClosesNewContent() { RunFailedCapacityInsertion(true); }

    void ConnectorTransferTests::RunFailedCapacityInsertion(bool partial)
    {
        const auto fixture=std::make_shared<PageFixture>();
        const auto pending=std::make_shared<PageFixture>();
        const auto cleanup=wil::scope_exit([fixture,pending]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([fixture,pending] {
                Window::Current().Content(nullptr);
                CleanupPage(pending);
                CleanupPage(fixture);
            })); } catch(...) { WEX::Logging::Log::Error(L"Failed insertion fixture cleanup failed."); }
        });
        VERIFY_SUCCEEDED(OnUI([fixture] {
            CreatePage(fixture,winrt::make<winrt::TerminalApp::implementation::ContentManager>(),true);
            Window::Current().Content(fixture->projectedPage); Window::Current().Activate();
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0),WaitForSingleObject(fixture->observations->started.get(),10000));
        VERIFY_SUCCEEDED(OnUI([fixture,pending,partial] {
            pending->manager=fixture->manager;
            const auto profile=fixture->page->_settings.ActiveProfiles().GetAt(0);
            const auto settings=fixture->page->_terminalSettingsCache->TryLookup(profile);
            pending->connection=winrt::make<CountingConnection>(pending->observations);
            pending->control=fixture->page->_CreateNewControlAndContent(settings,pending->connection);
            pending->contentId=pending->control.ContentId();
            const auto content=winrt::make<winrt::TerminalApp::implementation::TerminalPaneContent>(
                profile,fixture->page->_terminalSettingsCache,pending->control);
            const auto pane=std::make_shared<Pane>(content);
            VERIFY_IS_NOT_NULL(fixture->manager.TryLookupCore(pending->contentId));
            // A real bounds exception before membership, or after _tabs/MRU
            // publication at the later TabItems.InsertAt. Only fixture UI state
            // is withheld, and restored even when an assertion fails.
            if(partial) fixture->page->_tabView.TabItems().RemoveAt(0);
            const auto restoreItem=wil::scope_exit([&] {
                uint32_t index{};
                if(partial && !fixture->page->_tabView.TabItems().IndexOf(fixture->tab.TabViewItem(),index))
                {
                    fixture->page->_tabView.TabItems().InsertAt(0,fixture->tab.TabViewItem());
                    fixture->page->_tabView.SelectedItem(fixture->tab.TabViewItem());
                }
            });
            HRESULT result=S_OK;
            try { fixture->page->_CreateNewTabFromPane(pane,partial?1u:100u); }
            catch(const winrt::hresult_error& error) { result=error.code(); }
            VERIFY_ARE_EQUAL(static_cast<HRESULT>(E_BOUNDS),result);
            WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                L"Actual insertion failure: partial=%u tabs=%u pendingCloses=%u retainedCore=%u",
                partial?1u:0u,fixture->page->NumberOfTabs(),pending->observations->closes.load(),
                fixture->manager.TryLookupCore(pending->contentId)?1u:0u));
            VERIFY_ARE_EQUAL(1u,pending->observations->closes.load());
            VERIFY_IS_NULL(fixture->manager.TryLookupCore(pending->contentId));
            VERIFY_ARE_EQUAL(1u,fixture->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(1u,fixture->page->_mruTabs.Size());
            VERIFY_IS_TRUE(fixture->page->_tabs.GetAt(0)==fixture->tab);
            VERIFY_ARE_EQUAL(1u,fixture->observations->starts.load());
            VERIFY_ARE_EQUAL(0u,fixture->observations->closes.load());
            VERIFY_ARE_EQUAL(0u,fixture->closeWindowRequests.load());
            VERIFY_ARE_EQUAL(0u,pending->observations->starts.load());
        }));
    }

    void ConnectorTransferTests::AcknowledgedTransferRetainsSourceUntilCommit() { RunTransferScenario(MoveScenario::Commit); }
    void ConnectorTransferTests::CancelBeforeAdoptionPreservesOriginalView() { RunTransferScenario(MoveScenario::CancelBefore); }
    void ConnectorTransferTests::CancelAfterAdoptionRestoresSameContent() { RunTransferScenario(MoveScenario::CancelAfter); }
    void ConnectorTransferTests::DuplicateAdoptionCannotAttachTwice() { RunTransferScenario(MoveScenario::Duplicate); }
    void ConnectorTransferTests::ReentrantRollbackDuringInsertionRestoresSource() { RunTransferScenario(MoveScenario::ReentrantRollback); }
    void ConnectorTransferTests::TargetCloseDuringInsertionRestoresSource() { RunTransferScenario(MoveScenario::TargetClose); }
    void ConnectorTransferTests::SourceCloseDuringInsertionClosesOnlyMovedContent() { RunTransferScenario(MoveScenario::SourceClose); }
    void ConnectorTransferTests::ContextRevocationDuringInsertionRejectsLateAcknowledgment() { RunTransferScenario(MoveScenario::Revoke); }
    void ConnectorTransferTests::TransportInvalidationRestoresRetainedViewWithoutRestart() { RunTransferScenario(MoveScenario::Invalidate); }
    void ConnectorTransferTests::CancelDuringCoreAttachmentRestoresSource() { RunTransferScenario(MoveScenario::AttachCancel); }
    void ConnectorTransferTests::TargetWindowCloseDuringInsertionRestoresSource() { RunTransferScenario(MoveScenario::TargetWindowClose); }
    void ConnectorTransferTests::SourceWindowCloseDuringInsertionRevokesContent() { RunTransferScenario(MoveScenario::SourceWindowClose); }
    void ConnectorTransferTests::ManualPendingSourceLastTabCloseRevokesContent() { RunTransferScenario(MoveScenario::SourceWindowClose, true); }
    void ConnectorTransferTests::ManualPendingTargetLastTabCloseRestoresSource() { RunTransferScenario(MoveScenario::TargetWindowClose, true); }
    void ConnectorTransferTests::HiddenTabRollbackPreservesIndexSelectionAndOtherChannel() { RunTransferScenario(MoveScenario::HiddenCancel); }
    void ConnectorTransferTests::ContextRevocationDuringRollbackAttachmentClosesContent() { RunTransferScenario(MoveScenario::RestoreAttachRevoke); }
    void ConnectorTransferTests::ContextRevocationDuringRollbackInsertionClosesContent() { RunTransferScenario(MoveScenario::RestoreInsertRevoke); }
    void ConnectorTransferTests::CommittedMoveSurvivesSourceRemovalCallbackException() { RunTransferScenario(MoveScenario::CommitRemoveThrow); }
    void ConnectorTransferTests::CommittedMoveSurvivesSourceCloseCallbackException() { RunTransferScenario(MoveScenario::CommitNotifyThrow); }
    void ConnectorTransferTests::PendingMoveRejectsSecondDragBeforeDetachedProperties() { RunTransferScenario(MoveScenario::PendingDrag); }

    void ConnectorTransferTests::UntrustedContentCannotEnterProductionTransferRoute()
    {
        const auto fixture = std::make_shared<PageFixture>();
        const auto cleanup = wil::scope_exit([fixture]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([fixture]() { Window::Current().Content(nullptr); CleanupPage(fixture); })); }
            catch (...) { WEX::Logging::Log::Error(L"Production admission cleanup failed."); }
        });
        VERIFY_SUCCEEDED(OnUI([fixture]() {
            CreatePage(fixture, winrt::make<winrt::TerminalApp::implementation::ContentManager>(), true);
            Window::Current().Content(fixture->projectedPage); Window::Current().Activate();
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->observations->started.get(), 10000));
        VERIFY_SUCCEEDED(OnUI([fixture]() {
            winrt::TerminalApp::ConnectorMoveIdentity identity{};
            VERIFY_IS_TRUE(fixture->page->_BeginMove(fixture->tab, identity) == winrt::guid{});
            VERIFY_ARE_EQUAL(0ull, identity.ContentId);
            VERIFY_IS_TRUE(winrt::get_self<winrt::TerminalApp::implementation::ContentManager>(fixture->manager)->_moves.empty());
            VERIFY_ARE_EQUAL(fixture->contentId, fixture->control.ContentId());
            VERIFY_ARE_EQUAL(1u, fixture->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(1u, fixture->observations->starts.load());
            VERIFY_ARE_EQUAL(0u, fixture->observations->closes.load());
        }));
    }

    void ConnectorTransferTests::RunTransferScenario(MoveScenario scenario, bool manualWindowClose)
    {
        struct MoveFixture
        {
            winrt::guid token{};
            IAsyncOperation<bool> adoption{ nullptr };
            IAsyncOperation<bool> duplicate{ nullptr };
            std::atomic<bool> duplicateAccepted{ true };
            wil::unique_handle duplicateCompleted{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
            winrt::event_token insertionToken{};
            bool insertionSubscribed{};
            bool sourceInsertionSubscribed{};
            winrt::event_token closeNotificationToken{};
            bool closeNotificationSubscribed{};
            std::atomic<uint32_t> insertionCallbacks{ 0 };
            winrt::event_token attachmentToken{};
            bool attachmentSubscribed{};
            winrt::Microsoft::Terminal::Control::ControlInteractivity core{ nullptr };
            std::shared_ptr<ConnectionObservations> otherObservations{ std::make_shared<ConnectionObservations>() };
            winrt::TerminalApp::Tab otherTab{ nullptr };
            std::atomic<HRESULT> result{ E_PENDING };
            std::atomic<bool> accepted{ false };
            wil::unique_handle completed{ CreateEventW(nullptr, TRUE, FALSE, nullptr) };
        };
        const auto source = std::make_shared<PageFixture>();
        const auto target = std::make_shared<PageFixture>();
        const auto move = std::make_shared<MoveFixture>();
        const auto cleanup = wil::scope_exit([source, target, move]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([source, target, move]() {
                if (source->manager)
                    winrt::get_self<winrt::TerminalApp::implementation::ContentManager>(source->manager)->_RollbackMove(move->token);
                if (target->page && move->insertionSubscribed) target->page->_tabs.VectorChanged(move->insertionToken);
                if (source->page && move->sourceInsertionSubscribed) source->page->_tabs.VectorChanged(move->insertionToken);
                if (source->projectedPage && move->closeNotificationSubscribed) source->projectedPage.CloseWindowRequested(move->closeNotificationToken);
                if (move->core && move->attachmentSubscribed) move->core.Attached(move->attachmentToken);
                move->adoption = nullptr;
                move->duplicate = nullptr;
                Window::Current().Content(nullptr); CleanupPage(target); CleanupPage(source);
            })); }
            catch (...) { WEX::Logging::Log::Error(L"Acknowledged transfer cleanup threw."); }
        });
        VERIFY_SUCCEEDED(OnUI([source, target]() {
            const auto manager = winrt::make<winrt::TerminalApp::implementation::ContentManager>();
            CreatePage(source, manager, true); CreatePage(target, manager, false);
            Window::Current().Content(source->projectedPage); Window::Current().Activate();
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(source->initialized.get(), 10000));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(source->observations->started.get(), 10000));
        if (scenario == MoveScenario::HiddenCancel)
        {
            VERIFY_SUCCEEDED(OnUI([source, move]() {
                const auto profile = source->page->_settings.ActiveProfiles().GetAt(0);
                const auto otherControl = source->page->_CreateNewControlAndContent(
                    source->page->_terminalSettingsCache->TryLookup(profile), winrt::make<CountingConnection>(move->otherObservations));
                move->otherTab = source->page->_CreateNewTabFromPane(std::make_shared<Pane>(
                    winrt::make<winrt::TerminalApp::implementation::TerminalPaneContent>(
                        profile, source->page->_terminalSettingsCache, otherControl), true));
            }));
            VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(move->otherObservations->started.get(), 10000));
        }
        VERIFY_SUCCEEDED(OnUI([source, target, move, scenario, manualWindowClose]() {
            using namespace winrt::TerminalApp::implementation;
            // Synthetic COPIED owner inputs at the private production callee;
            // never authenticated admission of the test-owned connection.
            ConnectorMoveIdentity identity;
            identity.ContentId = source->contentId;
            identity.Connection.Kind = Connector::Shell::ConnectorConnectionIdentityKind::Live;
            identity.Connection.ProcessId = GetCurrentProcessId();
            identity.Connection.LaunchId[0] = 1; identity.Connection.ContextId[0] = 2;
            identity.Connection.SessionId[0] = 3;
            identity.Connection.Generation = 4; identity.Connection.InvalidationRevision = 5;
            SourceRestoration restoration;
            restoration.Page = winrt::make_weak(source->projectedPage);
            restoration.SourceTab = source->tab;
            restoration.Profile = source->page->_settings.ActiveProfiles().GetAt(0);
            restoration.Index = 0; restoration.SelectedTab = scenario == MoveScenario::HiddenCancel ? move->otherTab : source->tab;
            const auto manager = winrt::get_self<ContentManager>(source->manager);
            move->token = manager->_RetainMove(source->control, identity, restoration);
            // Baseline is explicit rejection/no mutation; desired first RED is
            // a missing retained transaction, after genuine live content setup.
            VERIFY_IS_TRUE(move->token != winrt::guid{});
            VERIFY_ARE_EQUAL(scenario == MoveScenario::HiddenCancel ? 2u : 1u, source->page->NumberOfTabs());
            VERIFY_IS_TRUE(manager->_RetainMove(source->control, identity, restoration) == winrt::guid{});
            if (scenario == MoveScenario::CancelBefore)
            {
                manager->_RollbackMove(move->token);
                VERIFY_IS_NULL(manager->_FindMove(move->token));
                VERIFY_ARE_EQUAL(source->contentId, source->control.ContentId());
                VERIFY_ARE_EQUAL(1u, source->page->NumberOfTabs());
                VERIFY_ARE_EQUAL(0u, target->page->NumberOfTabs());
                VERIFY_ARE_EQUAL(1u, source->observations->starts.load());
                VERIFY_ARE_EQUAL(0u, source->observations->closes.load());
                return;
            }
            if (scenario == MoveScenario::ReentrantRollback || scenario == MoveScenario::TargetClose ||
                scenario == MoveScenario::SourceClose || scenario == MoveScenario::Revoke || scenario == MoveScenario::Invalidate ||
                scenario == MoveScenario::TargetWindowClose || scenario == MoveScenario::SourceWindowClose)
            {
                move->insertionToken = target->page->_tabs.VectorChanged([source, target, move, scenario, manualWindowClose](auto&&, auto&& args) {
                    if (args.CollectionChange() != winrt::Windows::Foundation::Collections::CollectionChange::ItemInserted ||
                        move->insertionCallbacks.fetch_add(1) != 0) return;
                    const auto manager = winrt::get_self<ContentManager>(source->manager);
                    if (scenario == MoveScenario::TargetClose) target->page->_RemoveTab(target->page->_tabs.GetAt(args.Index()));
                    else if (scenario == MoveScenario::SourceClose) source->page->_RemoveTab(source->tab);
                    else if (scenario == MoveScenario::TargetWindowClose)
                    {
                        if (manualWindowClose) target->closeAction = target->page->_HandleCloseTabRequested(target->page->_tabs.GetAt(args.Index()));
                        else target->page->CloseWindow();
                    }
                    else if (scenario == MoveScenario::SourceWindowClose)
                    {
                        if (manualWindowClose) source->closeAction = source->page->_HandleCloseTabRequested(source->tab);
                        else source->page->CloseWindow();
                    }
                    else if (scenario == MoveScenario::Revoke) manager->_InvalidateMoves(true);
                    else if (scenario == MoveScenario::Invalidate)
                    {
                        // Mechanical transport-ended boundary only. Imported-DLL
                        // identity fixtures prove real Ended/current revision.
                        source->connection.Close();
                        manager->_InvalidateMoves(false);
                    }
                    else manager->_RollbackMove(move->token);
                });
                move->insertionSubscribed = true;
            }
            if (scenario == MoveScenario::AttachCancel)
            {
                move->core = source->manager.TryLookupCore(source->contentId);
                move->attachmentToken = move->core.Attached([source, move](auto&&, auto&&) {
                    ++move->insertionCallbacks;
                    move->attachmentSubscribed = false;
                    move->core.Attached(move->attachmentToken);
                    winrt::get_self<ContentManager>(source->manager)->_RollbackMove(move->token);
                });
                move->attachmentSubscribed = true;
            }
            move->adoption = target->page->_AdoptRetainedMoveAsync(move->token, 0);
            if (scenario == MoveScenario::PendingDrag)
            {
                const auto pending = manager->_FindMove(move->token);
                VERIFY_IS_NOT_NULL(pending);
                VERIFY_IS_TRUE(pending->Detached);
                const bool sourceEligible = source->page->_CanStartTabDrag(source->tab);
                const bool targetEligible = target->page->_CanStartTabDrag(pending->TargetTab);
                WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                    L"Pending drag eligibility: detachedSource=%u provisionalTarget=%u", sourceEligible, targetEligible));
                VERIFY_IS_FALSE(sourceEligible);
                VERIFY_IS_FALSE(targetEligible);
            }
            move->adoption.Completed([move](const IAsyncOperation<bool>& action, AsyncStatus) {
                try { move->accepted = action.GetResults(); move->result = S_OK; }
                catch (...) { move->result = winrt::to_hresult(); }
                SetEvent(move->completed.get());
            });
            if (scenario == MoveScenario::Duplicate)
            {
                move->duplicate = target->page->_AdoptRetainedMoveAsync(move->token, 0);
                move->duplicate.Completed([move](const IAsyncOperation<bool>& action, AsyncStatus) {
                    try { move->duplicateAccepted = action.GetResults(); }
                    catch (...) { move->duplicateAccepted = true; }
                    SetEvent(move->duplicateCompleted.get());
                });
            }
            Window::Current().Content(target->projectedPage);
            if (scenario == MoveScenario::Commit || scenario == MoveScenario::CancelAfter || scenario == MoveScenario::Duplicate)
                VERIFY_ARE_EQUAL(1u, source->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(scenario == MoveScenario::SourceWindowClose ? 1u : 0u, source->closeWindowRequests.load());
        }));
        if (scenario == MoveScenario::CancelBefore) return;
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(move->completed.get(), 10000));
        VERIFY_SUCCEEDED(move->result.load());
        VERIFY_SUCCEEDED(OnUI([source, target, move]() {
            const auto retained = winrt::get_self<winrt::TerminalApp::implementation::ContentManager>(source->manager)->_FindMove(move->token);
            WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                L"Adoption result=%u retained=%u phase=%u sourceTabs=%u targetTabs=%u starts=%u closes=%u targetWidth=%f targetHeight=%f",
                move->accepted.load(), retained ? 1u : 0u, retained ? static_cast<uint32_t>(retained->Phase) : 99u,
                source->page->NumberOfTabs(), target->page->NumberOfTabs(), source->observations->starts.load(), source->observations->closes.load(),
                retained && retained->TargetControl ? retained->TargetControl.ActualWidth() : -1.0,
                retained && retained->TargetControl ? retained->TargetControl.ActualHeight() : -1.0));
        }));
        const bool interrupted = scenario == MoveScenario::ReentrantRollback || scenario == MoveScenario::TargetClose ||
            scenario == MoveScenario::SourceClose || scenario == MoveScenario::Revoke || scenario == MoveScenario::Invalidate ||
            scenario == MoveScenario::AttachCancel || scenario == MoveScenario::TargetWindowClose || scenario == MoveScenario::SourceWindowClose;
        if (interrupted) VERIFY_IS_FALSE(move->accepted.load());
        else VERIFY_IS_TRUE(move->accepted.load());
        if (scenario == MoveScenario::Duplicate)
        {
            VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(move->duplicateCompleted.get(), 10000));
            VERIFY_IS_FALSE(move->duplicateAccepted.load());
        }
        if (scenario == MoveScenario::CancelAfter || scenario == MoveScenario::HiddenCancel || interrupted ||
            scenario == MoveScenario::RestoreAttachRevoke || scenario == MoveScenario::RestoreInsertRevoke)
        {
            VERIFY_SUCCEEDED(OnUI([source, target, move, scenario]() {
                const auto manager = winrt::get_self<winrt::TerminalApp::implementation::ContentManager>(source->manager);
                if (scenario == MoveScenario::RestoreAttachRevoke)
                {
                    move->core = source->manager.TryLookupCore(source->contentId);
                    move->attachmentToken = move->core.Attached([source, move](auto&&, auto&&) {
                        ++move->insertionCallbacks;
                        move->attachmentSubscribed = false;
                        move->core.Attached(move->attachmentToken);
                        winrt::get_self<winrt::TerminalApp::implementation::ContentManager>(source->manager)->_InvalidateMoves(true);
                    });
                    move->attachmentSubscribed = true;
                }
                if (scenario == MoveScenario::RestoreInsertRevoke)
                {
                    move->insertionToken = source->page->_tabs.VectorChanged([source, move](auto&&, auto&& args) {
                        if (args.CollectionChange() != winrt::Windows::Foundation::Collections::CollectionChange::ItemInserted ||
                            move->insertionCallbacks.fetch_add(1) != 0) return;
                        winrt::get_self<winrt::TerminalApp::implementation::ContentManager>(source->manager)->_InvalidateMoves(true);
                    });
                    move->sourceInsertionSubscribed = true;
                }
                if (scenario == MoveScenario::CancelAfter || scenario == MoveScenario::HiddenCancel ||
                    scenario == MoveScenario::RestoreAttachRevoke || scenario == MoveScenario::RestoreInsertRevoke) manager->_RollbackMove(move->token);
                VERIFY_IS_NULL(manager->_FindMove(move->token));
                VERIFY_IS_FALSE(manager->_CommitMove(move->token));
                VERIFY_ARE_EQUAL(0u, target->page->NumberOfTabs());
                VERIFY_ARE_EQUAL(scenario == MoveScenario::SourceWindowClose ? 1u : 0u, source->closeWindowRequests.load());
                VERIFY_ARE_EQUAL(scenario == MoveScenario::TargetWindowClose ? 1u : 0u, target->closeWindowRequests.load());
                VERIFY_ARE_EQUAL(1u, source->observations->starts.load());
                if (scenario == MoveScenario::SourceClose || scenario == MoveScenario::SourceWindowClose || scenario == MoveScenario::Revoke ||
                    scenario == MoveScenario::RestoreAttachRevoke || scenario == MoveScenario::RestoreInsertRevoke)
                {
                    VERIFY_IS_NULL(source->manager.TryLookupCore(source->contentId));
                    VERIFY_ARE_EQUAL(1u, source->observations->closes.load());
                }
                else
                {
                    VERIFY_ARE_EQUAL(scenario == MoveScenario::HiddenCancel ? 2u : 1u, source->page->NumberOfTabs());
                    VERIFY_ARE_EQUAL(scenario == MoveScenario::Invalidate ? 1u : 0u, source->observations->closes.load());
                    VERIFY_IS_NOT_NULL(source->manager.TryLookupCore(source->contentId));
                    source->tab = source->page->_tabs.GetAt(0);
                    const auto restored = source->page->_GetTabImpl(source->tab)->GetActiveTerminalControl();
                    // ContentId is unavailable on a detached wrapper. Assert
                    // restoration prerequisites before querying that property.
                    VERIFY_IS_NOT_NULL(restored);
                    VERIFY_IS_TRUE(restored != source->control);
                    VERIFY_IS_TRUE(restored.Connection() == source->connection);
                    VERIFY_ARE_EQUAL(source->contentId, restored.ContentId());
                    source->control = restored;
                    if (scenario == MoveScenario::HiddenCancel)
                    {
                        VERIFY_IS_TRUE(source->page->_tabs.GetAt(1) == move->otherTab);
                        VERIFY_ARE_EQUAL(1u, source->page->_GetFocusedTabIndex().value());
                        VERIFY_ARE_EQUAL(1u, move->otherObservations->starts.load());
                        VERIFY_ARE_EQUAL(0u, move->otherObservations->closes.load());
                    }
                }
                if (scenario != MoveScenario::CancelAfter && scenario != MoveScenario::HiddenCancel)
                    VERIFY_ARE_EQUAL(1u, move->insertionCallbacks.load());
            }));
            return;
        }
        VERIFY_SUCCEEDED(OnUI([source, target, move, scenario]() {
            VERIFY_ARE_EQUAL(1u, source->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(1u, target->page->NumberOfTabs());
            target->tab = target->page->_tabs.GetAt(0);
            target->control = target->page->_GetTabImpl(target->tab)->GetActiveTerminalControl();
            target->contentId = source->contentId;
            VERIFY_ARE_EQUAL(source->contentId, target->control.ContentId());
            VERIFY_IS_TRUE(target->control.Connection() == source->connection);
            VERIFY_IS_TRUE(target->control.ActualWidth() > 0 && target->control.ActualHeight() > 0);
            VERIFY_ARE_EQUAL(1u, source->observations->starts.load());
            VERIFY_ARE_EQUAL(0u, source->observations->closes.load());
            const auto manager = winrt::get_self<winrt::TerminalApp::implementation::ContentManager>(source->manager);
            if (scenario == MoveScenario::CommitRemoveThrow)
            {
                move->insertionToken = source->page->_tabs.VectorChanged([](auto&&, auto&& args) {
                    if (args.CollectionChange() == winrt::Windows::Foundation::Collections::CollectionChange::ItemRemoved)
                        winrt::throw_hresult(E_FAIL);
                });
                move->sourceInsertionSubscribed = true;
            }
            if (scenario == MoveScenario::CommitNotifyThrow)
            {
                move->closeNotificationToken = source->projectedPage.CloseWindowRequested([](auto&&, auto&&) { winrt::throw_hresult(E_FAIL); });
                move->closeNotificationSubscribed = true;
            }
            VERIFY_IS_TRUE(manager->_CommitMove(move->token));
            VERIFY_IS_FALSE(manager->_CommitMove(move->token));
            VERIFY_ARE_EQUAL(0u, source->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(1u, target->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(1u, source->closeWindowRequests.load());
            VERIFY_ARE_EQUAL(0u, target->closeWindowRequests.load());
            VERIFY_ARE_EQUAL(1u, source->observations->starts.load());
            VERIFY_ARE_EQUAL(0u, source->observations->closes.load());
        }));
    }

    void ConnectorTransferTests::CreatePage(const std::shared_ptr<PageFixture>& fixture,
                                            const winrt::TerminalApp::ContentManager& manager, bool seed, bool fixedProfile)
    {
        CascadiaSettings settings{ LR"({
            "showTabsInTitlebar": false,
            "defaultProfile": "{6239a42c-1111-49a3-80bd-e8fdd045185c}",
            "profiles": [{ "name": "content-boundary fixture",
                "guid": "{6239a42c-1111-49a3-80bd-e8fdd045185c}" }]
        })", L"" };
        if (fixedProfile)
            settings = CascadiaSettings{ LR"({
                "showTabsInTitlebar": false,
                "defaultProfile": "{976d1c7d-7a49-4e5a-9471-f818a1bb7900}",
                "profiles": [{ "name": "Connector Shell", "guid": "{976d1c7d-7a49-4e5a-9471-f818a1bb7900}",
                    "commandline": "", "startingDirectory": "", "reloadEnvironmentVariables": false,
                    "allowVtClipboardWrite": false }]
            })", L"" };
        fixture->manager = manager;
        fixture->projectedPage = winrt::TerminalApp::TerminalPage{
            winrt::make<winrt::TerminalApp::implementation::WindowProperties>(), manager };
        fixture->page.copy_from(winrt::get_self<winrt::TerminalApp::implementation::TerminalPage>(fixture->projectedPage));
        HWND hostWindow{};
        winrt::check_hresult(winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread().as<ICoreWindowInterop>()->get_WindowHandle(&hostWindow));
        winrt::check_hresult(fixture->page->Initialize(hostWindow));
        fixture->page->SetSettings(settings, false);
        fixture->page->Create();
        fixture->initializedToken = fixture->projectedPage.Initialized([fixture](auto&&, auto&&) {
            SetEvent(fixture->initialized.get());
        });
        fixture->initializedSubscribed = true;
        fixture->closeWindowToken = fixture->projectedPage.CloseWindowRequested([fixture](auto&&, auto&&) {
            ++fixture->closeWindowRequests;
            SetEvent(fixture->closeCompleted.get());
        });
        fixture->closeWindowSubscribed = true;
        if (seed)
        {
            const auto profile = settings.ActiveProfiles().GetAt(0);
            fixture->connection = winrt::make<CountingConnection>(fixture->observations);
            fixture->control = fixture->page->_CreateNewControlAndContent(
                fixture->page->_terminalSettingsCache->TryLookup(profile), fixture->connection);
            fixture->contentId = fixture->control.ContentId();
            fixture->tab = fixture->page->_CreateNewTabFromPane(std::make_shared<Pane>(
                winrt::make<winrt::TerminalApp::implementation::TerminalPaneContent>(
                    profile, fixture->page->_terminalSettingsCache, fixture->control), true));
        }
        fixture->projectedPage.Width(800);
        fixture->projectedPage.Height(500);
    }

    void ConnectorTransferTests::CleanupPage(const std::shared_ptr<PageFixture>& fixture)
    {
        if (fixture->savedCommandDialog) fixture->savedCommandDialog.Hide();
        if (IsWindow(fixture->previousForeground) && IsSavedCommandHostWindow(GetForegroundWindow(), fixture->gestureHost))
            SetForegroundWindow(fixture->previousForeground);
        if (fixture->projectedPage)
        {
            if (fixture->initializedSubscribed) fixture->projectedPage.Initialized(fixture->initializedToken);
            if (fixture->closeWindowSubscribed) fixture->projectedPage.CloseWindowRequested(fixture->closeWindowToken);
        }
        if (fixture->page)
        {
            std::vector<winrt::TerminalApp::Tab> tabs;
            for (const auto tab : fixture->page->_tabs) tabs.push_back(tab);
            for (const auto tab : tabs) fixture->page->_RemoveTab(tab);
        }
        if (fixture->control) fixture->control.Close();
        if (fixture->tab) fixture->tab.Shutdown();
        if (fixture->manager)
        {
            if (const auto core = fixture->manager.TryLookupCore(fixture->contentId)) core.Close();
        }
        fixture->closeAction = nullptr;
        fixture->tab = nullptr;
        fixture->control = nullptr;
        fixture->connection = nullptr;
        fixture->page = nullptr;
        fixture->projectedPage = nullptr;
        fixture->manager = nullptr;
    }

// Counting content exercises these production-used presentation/cleanup
    // callees, not authenticated admission. Actual refusal is tested in the DLL.
    winrt::TerminalApp::Tab ConnectorTransferTests::SeedCapacityTab(
        const std::shared_ptr<PageFixture>& fixture, const std::shared_ptr<ConnectionObservations>& observations)
    {
        const auto profile=fixture->page->_settings.ActiveProfiles().GetAt(0);
        const auto control=fixture->page->_CreateNewControlAndContent(
            fixture->page->_terminalSettingsCache->TryLookup(profile),winrt::make<CountingConnection>(observations));
        return fixture->page->_CreateNewTabFromPane(std::make_shared<Pane>(
            winrt::make<winrt::TerminalApp::implementation::TerminalPaneContent>(
                profile,fixture->page->_terminalSettingsCache,control),true));
    }

    void ConnectorTransferTests::CapacityDeniedCommonCreation() { RunCapacityCase(0); }
    void ConnectorTransferTests::CapacityDeniedDuplicateNoRename() { RunCapacityCase(1); }
    void ConnectorTransferTests::CapacityRefusalNeverRemovesOnlyView() { RunCapacityCase(2); }
    void ConnectorTransferTests::CapacityReservedFailedNeverRetainsView() { RunCapacityCase(3); }
    void ConnectorTransferTests::CapacityFocusedRefusalUsesMru() { RunCapacityCase(4); }
    void ConnectorTransferTests::CapacityBackgroundRefusalPreservesFocus() { RunCapacityCase(5); }

    void ConnectorTransferTests::RunCapacityCase(unsigned scenario)
    {
        const auto fixture=std::make_shared<PageFixture>();
        const auto bObs=std::make_shared<ConnectionObservations>(), cObs=std::make_shared<ConnectionObservations>();
        const auto cleanup=wil::scope_exit([fixture]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([fixture] { Window::Current().Content(nullptr); CleanupPage(fixture); })); }
            catch(...) { WEX::Logging::Log::Error(L"Capacity case cleanup failed."); }
        });
        VERIFY_SUCCEEDED(OnUI([fixture,scenario] {
            CreatePage(fixture,winrt::make<winrt::TerminalApp::implementation::ContentManager>(),true,scenario<=1);
            Window::Current().Content(fixture->projectedPage); Window::Current().Activate();
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0),WaitForSingleObject(fixture->observations->started.get(),10000));
        VERIFY_SUCCEEDED(OnUI([fixture,bObs,cObs,scenario] {
            if(scenario<=1)
            {
                VERIFY_IS_TRUE(Microsoft::Terminal::ConnectorPolicy::IsFixedProfile(fixture->page->_settings.ActiveProfiles().GetAt(0)));
                fixture->page->SetShellCreationAvailable(false);
                if(scenario==0)
                {
                    // No bound client in strict TestHost: a known UI denial must
                    // exit before reaching that unauthenticated factory.
                    VERIFY_IS_NULL(fixture->page->_MakeTerminalPane(nullptr,fixture->tab,nullptr));
                    VERIFY_ARE_EQUAL(1u,fixture->page->NumberOfTabs());
                }
                else
                {
                    fixture->page->_GetTabImpl(fixture->tab)->SetTabText(L"source title");
                    const auto focused=SeedCapacityTab(fixture,bObs);
                    fixture->page->_GetTabImpl(focused)->SetTabText(L"keep focused title");
                    fixture->page->_DuplicateTab(*fixture->page->_GetTabImpl(fixture->tab));
                    VERIFY_ARE_EQUAL(2u,fixture->page->NumberOfTabs());
                    VERIFY_IS_TRUE(fixture->page->_GetFocusedTabImpl()->GetTabText()==L"keep focused title");
                    VERIFY_IS_TRUE(fixture->page->_tabs.GetAt(fixture->page->_GetFocusedTabIndex().value())==focused);
                }
                VERIFY_ARE_EQUAL(0u,fixture->observations->closes.load());
            }
            else if(scenario<=3)
            {
                const bool refused=scenario==2;
                fixture->page->_settings.ActiveProfiles().GetAt(0).CloseOnExit(CloseOnExitMode::Never);
                const auto content=fixture->page->_GetTabImpl(fixture->tab)->GetActiveContent().as<winrt::TerminalApp::TerminalPaneContent>();
                const auto impl=winrt::get_self<winrt::TerminalApp::implementation::TerminalPaneContent>(content);
                impl->_ApplyConnectionEndPolicy(ConnectionState::Connecting,ConnectionState::Failed,refused);
                VERIFY_ARE_EQUAL(refused?0u:1u,fixture->page->NumberOfTabs());
                VERIFY_ARE_EQUAL(refused?1u:0u,fixture->observations->closes.load());
                VERIFY_ARE_EQUAL(0u,fixture->closeWindowRequests.load());
                if(!refused)
                {
                    impl->_ApplyConnectionEndPolicy(ConnectionState::Connected,ConnectionState::Closed,false);
                    VERIFY_ARE_EQUAL(1u,fixture->page->NumberOfTabs());
                    VERIFY_ARE_EQUAL(0u,fixture->observations->closes.load());
                }
            }
            else
            {
                fixture->page->_settings.GlobalSettings().TabSwitcherMode(TabSwitcherMode::InOrder);
                const auto b=SeedCapacityTab(fixture,bObs);
                SeedCapacityTab(fixture,cObs);
                fixture->page->_UpdatedSelectedTab(fixture->tab);
                fixture->page->_tabView.SelectedItem(fixture->tab.TabViewItem());
                if(scenario==4)
                {
                    fixture->page->_UpdatedSelectedTab(b);
                    fixture->page->_tabView.SelectedItem(b.TabViewItem());
                }
                fixture->page->_RemoveTab(b,true);
                VERIFY_ARE_EQUAL(2u,fixture->page->NumberOfTabs());
                VERIFY_IS_TRUE(fixture->page->_tabs.GetAt(fixture->page->_GetFocusedTabIndex().value())==fixture->tab);
                VERIFY_ARE_EQUAL(1u,bObs->closes.load()); VERIFY_ARE_EQUAL(0u,cObs->closes.load());
                VERIFY_ARE_EQUAL(0u,fixture->observations->closes.load());
            }
        }));
    }

    void ConnectorTransferTests::CapacityPrimaryOnlyAcrossPeers()
    {
        const auto a=std::make_shared<PageFixture>(), b=std::make_shared<PageFixture>(), fresh=std::make_shared<PageFixture>();
        const auto cleanup=wil::scope_exit([a,b,fresh]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([a,b,fresh] { Window::Current().Content(nullptr); CleanupPage(fresh); CleanupPage(b); CleanupPage(a); })); }
            catch(...) { WEX::Logging::Log::Error(L"Capacity peers cleanup failed."); }
        });
        VERIFY_SUCCEEDED(OnUI([a,b,fresh] {
            const auto manager=winrt::make<winrt::TerminalApp::implementation::ContentManager>();
            CreatePage(a,manager,true); CreatePage(b,manager,false);
            a->page->SetShellCreationAvailable(false); b->page->SetShellCreationAvailable(false);
            CreatePage(fresh,manager,false); fresh->page->SetShellCreationAvailable(false);
            Controls::Grid grid;
            grid.Children().Append(a->projectedPage); grid.Children().Append(b->projectedPage); grid.Children().Append(fresh->projectedPage);
            Window::Current().Content(grid); Window::Current().Activate();
        }));
        for(const auto& fixture:{a,b,fresh})
            VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0),WaitForSingleObject(fixture->initialized.get(),10000));
        VERIFY_SUCCEEDED(OnUI([a,b,fresh] {
            const auto named=[](const DependencyObject& root, const winrt::hstring& name) {
                std::vector<DependencyObject> pending{root};
                while(!pending.empty())
                {
                    const auto current=pending.back(); pending.pop_back();
                    if(const auto element=current.try_as<FrameworkElement>(); element && element.Name()==name)
                        return element.as<Controls::Button>();
                    for(int i=0;i<Media::VisualTreeHelper::GetChildrenCount(current);++i)
                        pending.push_back(Media::VisualTreeHelper::GetChild(current,i));
                }
                return Controls::Button{nullptr};
            };
            for(const auto& fixture:{a,b,fresh})
            {
                const auto button=fixture->page->_newTabButton;
                const auto primary=named(button,L"PrimaryButton"), secondary=named(button,L"SecondaryButton");
                VERIFY_IS_NOT_NULL(primary); VERIFY_IS_NOT_NULL(secondary);
                VERIFY_IS_FALSE(primary.IsEnabled());
                VERIFY_IS_TRUE(button.IsEnabled()); VERIFY_IS_TRUE(secondary.IsEnabled());
                bool settingsUsable=false;
                for(const auto& item:button.Flyout().as<Controls::MenuFlyout>().Items())
                    if(const auto menu=item.try_as<Controls::MenuFlyoutItem>())
                        if(const auto icon=menu.Icon().try_as<Controls::SymbolIcon>(); icon && icon.Symbol()==Controls::Symbol::Setting)
                            settingsUsable=menu.IsEnabled();
                VERIFY_IS_TRUE(settingsUsable);
                fixture->page->SetShellCreationAvailable(true);
                VERIFY_IS_TRUE(primary.IsEnabled()); VERIFY_IS_TRUE(secondary.IsEnabled());
                fixture->page->SetShellCreationAvailable(false);
                fixture->page->_CreateNewTabFlyout();
                const auto profile=fixture->page->_settings.ActiveProfiles().GetAt(0);
                VERIFY_IS_FALSE(fixture->page->_CreateNewTabFlyoutProfile(profile,0,L"").IsEnabled());
            }
            a->page->OpenSettingsUI();
            VERIFY_ARE_EQUAL(2u,a->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(0u,b->page->NumberOfTabs()); VERIFY_ARE_EQUAL(0u,fresh->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(0u,a->closeWindowRequests.load());
        }));
    }

    void ConnectorTransferTests::EmptyPeerInitializesWithoutOpeningConnection()
    {
        const auto fixture = std::make_shared<PageFixture>();
        const auto cleanup = wil::scope_exit([fixture]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([fixture]() { Window::Current().Content(nullptr); CleanupPage(fixture); })); }
            catch (...) { WEX::Logging::Log::Error(L"Empty peer cleanup threw."); }
        });
        VERIFY_SUCCEEDED(OnUI([fixture]() {
            CreatePage(fixture, winrt::make<winrt::TerminalApp::implementation::ContentManager>(), false);
            Window::Current().Content(fixture->projectedPage);
            Window::Current().Activate();
        }));
        // Real first layout must finish empty. No implicit startup NewTab and no
        // factory injection: the page itself exposes its actual tab collection.
        const HANDLE completionEvents[]{ fixture->initialized.get(), fixture->closeCompleted.get() };
        const auto completion = WaitForMultipleObjects(2, completionEvents, FALSE, 10000);
        VERIFY_IS_TRUE(completion == WAIT_OBJECT_0 || completion == WAIT_OBJECT_0 + 1);
        VERIFY_ARE_EQUAL(0u, fixture->closeWindowRequests.load());
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->initialized.get(), 10000));
        VERIFY_SUCCEEDED(OnUI([fixture]() {
            VERIFY_ARE_EQUAL(0u, fixture->page->NumberOfTabs());
            VERIFY_IS_TRUE(fixture->projectedPage.ActualWidth() > 0);
        }));
    }

    void ConnectorTransferTests::RemainingSettingsTabKeepsWindowUntilItsManualClose()
    {
        const auto fixture = std::make_shared<PageFixture>();
        const auto cleanup = wil::scope_exit([fixture]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([fixture]() { Window::Current().Content(nullptr); CleanupPage(fixture); })); }
            catch (...) { WEX::Logging::Log::Error(L"Settings peer cleanup threw."); }
        });
        VERIFY_SUCCEEDED(OnUI([fixture]() {
            CreatePage(fixture, winrt::make<winrt::TerminalApp::implementation::ContentManager>(), true);
            Window::Current().Content(fixture->projectedPage); Window::Current().Activate();
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->observations->started.get(), 10000));
        VERIFY_SUCCEEDED(OnUI([fixture]() {
            fixture->page->OpenSettingsUI();
            VERIFY_ARE_EQUAL(2u, fixture->page->NumberOfTabs());
            fixture->closeAction = fixture->page->_HandleCloseTabRequested(fixture->tab);
            VERIFY_ARE_EQUAL(AsyncStatus::Completed, fixture->closeAction.Status());
            fixture->closeAction.GetResults();
            VERIFY_ARE_EQUAL(1u, fixture->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(0u, fixture->closeWindowRequests.load());
            VERIFY_ARE_EQUAL(1u, fixture->observations->closes.load());
            fixture->tab = fixture->page->_settingsTab;
            VERIFY_IS_NOT_NULL(fixture->tab);
            Window::Current().Content(fixture->projectedPage); Window::Current().Activate();
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->initialized.get(), 10000));
        VERIFY_SUCCEEDED(OnUI([fixture]() {
            VERIFY_ARE_EQUAL(1u, fixture->page->NumberOfTabs());
            VERIFY_IS_TRUE(winrt::get_self<winrt::TerminalApp::implementation::ContentManager>(fixture->manager)->_content.empty());
            fixture->closeAction = fixture->page->_HandleCloseTabRequested(fixture->tab);
            fixture->closeAction.Completed([fixture](const IAsyncAction& action, AsyncStatus) {
                try { action.GetResults(); fixture->closeResult = S_OK; }
                catch (...) { fixture->closeResult = winrt::to_hresult(); }
                SetEvent(fixture->closeCompleted.get());
            });
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->closeCompleted.get(), 10000));
        VERIFY_SUCCEEDED(fixture->closeResult.load());
        VERIFY_SUCCEEDED(OnUI([fixture]() {
            VERIFY_ARE_EQUAL(0u, fixture->page->NumberOfTabs());
            VERIFY_IS_NULL(fixture->page->_settingsTab);
            VERIFY_ARE_EQUAL(1u, fixture->closeWindowRequests.load());
            VERIFY_ARE_EQUAL(1u, fixture->observations->starts.load());
            VERIFY_ARE_EQUAL(1u, fixture->observations->closes.load());
            VERIFY_IS_TRUE(winrt::get_self<winrt::TerminalApp::implementation::ContentManager>(fixture->manager)->_content.empty());
        }));
    }

    void ConnectorTransferTests::DetachAttachAndBackRetainsContentAndConnection()
    {
        const auto source = std::make_shared<PageFixture>();
        const auto target = std::make_shared<PageFixture>();
        const auto cleanup = wil::scope_exit([source, target]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([source, target]() {
                Window::Current().Content(nullptr); CleanupPage(target); CleanupPage(source);
            })); }
            catch (...) { WEX::Logging::Log::Error(L"Same-content fixture cleanup threw."); }
        });
        VERIFY_SUCCEEDED(OnUI([source, target]() {
            const auto manager = winrt::make<winrt::TerminalApp::implementation::ContentManager>();
            CreatePage(source, manager, true);
            CreatePage(target, manager, false);
            Window::Current().Content(source->projectedPage);
            Window::Current().Activate();
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(source->initialized.get(), 10000));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(source->observations->started.get(), 10000));
        VERIFY_SUCCEEDED(OnUI([source, target]() {
            const auto retained = source->manager.TryLookupCore(source->contentId);
            source->manager.Detach(source->control);
            const auto profile = target->page->_settings.ActiveProfiles().GetAt(0);
            target->control = target->page->_AttachControlToContent(source->contentId);
            target->contentId = source->contentId;
            target->tab = target->page->_CreateNewTabFromPane(std::make_shared<Pane>(
                winrt::make<winrt::TerminalApp::implementation::TerminalPaneContent>(
                    profile, target->page->_terminalSettingsCache, target->control), true));
            VERIFY_IS_TRUE(retained == target->manager.TryLookupCore(target->contentId));
            VERIFY_ARE_EQUAL(source->contentId, target->control.ContentId());
            VERIFY_IS_TRUE(target->control.Connection() == source->connection);
            Window::Current().Content(target->projectedPage);
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(target->initialized.get(), 10000));
        VERIFY_SUCCEEDED(OnUI([source, target]() {
            VERIFY_IS_TRUE(target->control.ActualWidth() > 0);
            target->manager.Detach(target->control);
            // Remove only detached view wrappers; neither removal may close core.
            target->page->_RemoveTab(target->tab);
            source->page->_RemoveTab(source->tab);
            source->control = source->page->_AttachControlToContent(source->contentId);
            source->tab = source->page->_CreateNewTabFromPane(std::make_shared<Pane>(
                winrt::make<winrt::TerminalApp::implementation::TerminalPaneContent>(
                    source->page->_settings.ActiveProfiles().GetAt(0),
                    source->page->_terminalSettingsCache, source->control), true));
            Window::Current().Content(source->projectedPage);
            VERIFY_ARE_EQUAL(source->contentId, source->control.ContentId());
            VERIFY_IS_TRUE(source->control.Connection() == source->connection);
            VERIFY_ARE_EQUAL(1u, source->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(0u, target->page->NumberOfTabs());
        }));
        VERIFY_ARE_EQUAL(1u, source->observations->starts.load());
        VERIFY_ARE_EQUAL(0u, source->observations->closes.load());
        // Characterization only: no transaction acknowledgment or SSH identity
        // was tested by directly exercising these existing mechanical helpers.
    }

    void ConnectorTransferTests::ManualLastTabClosePreservesOtherPeerConnection()
    {
        const auto source = std::make_shared<PageFixture>();
        const auto peer = std::make_shared<PageFixture>();
        const auto cleanup = wil::scope_exit([source, peer]() noexcept {
            try { VERIFY_SUCCEEDED(OnUI([source, peer]() {
                Window::Current().Content(nullptr); CleanupPage(source); CleanupPage(peer);
            })); }
            catch (...) { WEX::Logging::Log::Error(L"Manual peer isolation cleanup threw."); }
        });
        VERIFY_SUCCEEDED(OnUI([source, peer]() {
            const auto manager = winrt::make<winrt::TerminalApp::implementation::ContentManager>();
            CreatePage(source, manager, true); CreatePage(peer, manager, true);
            Window::Current().Content(peer->projectedPage); Window::Current().Activate();
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(peer->observations->started.get(), 10000));
        VERIFY_SUCCEEDED(OnUI([source]() { Window::Current().Content(source->projectedPage); }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(source->observations->started.get(), 10000));
        VERIFY_SUCCEEDED(OnUI([source, peer]() {
            VERIFY_ARE_NOT_EQUAL(source->contentId, peer->contentId);
            const auto peerCore = peer->manager.TryLookupCore(peer->contentId);
            VERIFY_IS_NOT_NULL(peerCore);
            source->closeAction = source->page->_HandleCloseTabRequested(source->tab);
            VERIFY_ARE_EQUAL(AsyncStatus::Completed, source->closeAction.Status());
            source->closeAction.GetResults();
            VERIFY_ARE_EQUAL(1u, source->closeWindowRequests.load());
            VERIFY_ARE_EQUAL(0u, source->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(1u, source->observations->starts.load());
            VERIFY_ARE_EQUAL(1u, source->observations->closes.load());
            VERIFY_IS_NULL(source->manager.TryLookupCore(source->contentId));
            VERIFY_ARE_EQUAL(0u, peer->closeWindowRequests.load());
            VERIFY_ARE_EQUAL(1u, peer->page->NumberOfTabs());
            VERIFY_ARE_EQUAL(1u, peer->observations->starts.load());
            VERIFY_ARE_EQUAL(0u, peer->observations->closes.load());
            VERIFY_IS_TRUE(peerCore == peer->manager.TryLookupCore(peer->contentId));
            VERIFY_IS_TRUE(peer->control.Connection() == peer->connection);
        }));
    }

    void ConnectorTransferTests::ManualLastTabCloseRequestsWindowClose()
    {
        const auto fixture = std::make_shared<PageFixture>();
        VERIFY_IS_TRUE(fixture->observations->started && fixture->initialized && fixture->closeCompleted);

        // Captured storage exists before cleanup and stays owned by callbacks.
        // Revoke UI callbacks and close actual content on its UI STA even on RED.
        const auto cleanup = wil::scope_exit([fixture]() noexcept {
            try
            {
            const auto result = OnUI([fixture]() {
                if (fixture->projectedPage)
                {
                    if (fixture->initializedSubscribed)
                        fixture->projectedPage.Initialized(fixture->initializedToken);
                    if (fixture->closeWindowSubscribed)
                        fixture->projectedPage.CloseWindowRequested(fixture->closeWindowToken);
                }
                if (fixture->tab) fixture->tab.Shutdown();
                if (fixture->control) fixture->control.Close();
                if (fixture->manager)
                {
                    if (const auto retained = fixture->manager.TryLookupCore(fixture->contentId)) retained.Close();
                }
                Window::Current().Content(nullptr);
                fixture->closeAction = nullptr;
                fixture->tab = nullptr;
                fixture->control = nullptr;
                fixture->connection = nullptr;
                fixture->page = nullptr;
                fixture->projectedPage = nullptr;
                fixture->manager = nullptr;
            });
            if (FAILED(result)) WEX::Logging::Log::Error(L"Connector Page fixture UI cleanup failed.");
            }
            catch (...) { WEX::Logging::Log::Error(L"Connector Page fixture UI cleanup threw."); }
        });

        VERIFY_SUCCEEDED(OnUI([fixture]() {
            CascadiaSettings settings{ LR"({
                "showTabsInTitlebar": false,
                "defaultProfile": "{6239a42c-1111-49a3-80bd-e8fdd045185c}",
                "profiles": [{ "name": "content-boundary fixture",
                    "guid": "{6239a42c-1111-49a3-80bd-e8fdd045185c}" }]
            })", L"" };
            fixture->manager = winrt::make<winrt::TerminalApp::implementation::ContentManager>();
            fixture->projectedPage = winrt::TerminalApp::TerminalPage{
                winrt::make<winrt::TerminalApp::implementation::WindowProperties>(), fixture->manager };
            fixture->page.copy_from(winrt::get_self<winrt::TerminalApp::implementation::TerminalPage>(fixture->projectedPage));
            // Real Page initialization establishes its owning HWND and throttled
            // state-change callback before the first connection can Start.
            HWND hostWindow{};
            winrt::check_hresult(winrt::Windows::UI::Core::CoreWindow::GetForCurrentThread().as<ICoreWindowInterop>()->get_WindowHandle(&hostWindow));
            VERIFY_IS_NOT_NULL(hostWindow);
            winrt::check_hresult(fixture->page->Initialize(hostWindow));
            fixture->page->SetSettings(settings, false);
            fixture->page->Create();
            fixture->initializedToken = fixture->projectedPage.Initialized([fixture](auto&&, auto&&) {
                SetEvent(fixture->initialized.get());
            });
            fixture->initializedSubscribed = true;
            fixture->closeWindowToken = fixture->projectedPage.CloseWindowRequested([fixture](auto&&, auto&&) {
                ++fixture->closeWindowRequests;
            });
            fixture->closeWindowSubscribed = true;

            const auto profile = settings.ActiveProfiles().GetAt(0);
            const auto controlSettings = fixture->page->_terminalSettingsCache->TryLookup(profile);
            fixture->connection = winrt::make<CountingConnection>(fixture->observations);
            fixture->control = fixture->page->_CreateNewControlAndContent(controlSettings, fixture->connection);
            fixture->contentId = fixture->control.ContentId();
            const auto paneContent = winrt::make<winrt::TerminalApp::implementation::TerminalPaneContent>(
                profile, fixture->page->_terminalSettingsCache, fixture->control);
            fixture->tab = fixture->page->_CreateNewTabFromPane(std::make_shared<Pane>(paneContent, true));
            // Seed BEFORE layout: no implicit NewTab, startup injection or factory call.
            fixture->projectedPage.Width(800);
            fixture->projectedPage.Height(500);
            Window::Current().Content(fixture->projectedPage);
            Window::Current().Activate();
        }));

        // TAEF worker waits, never the XAML STA. Setup failures are not the RED.
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->initialized.get(), 10000));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->observations->started.get(), 10000));
        VERIFY_ARE_EQUAL(1u, fixture->observations->starts.load());
        VERIFY_ARE_EQUAL(0u, fixture->observations->closes.load());
        VERIFY_ARE_EQUAL(0u, fixture->closeWindowRequests.load());

        VERIFY_SUCCEEDED(OnUI([fixture]() {
            VERIFY_IS_TRUE(fixture->control.ActualWidth() > 0 && fixture->control.ActualHeight() > 0);
            VERIFY_ARE_EQUAL(1u, fixture->page->NumberOfTabs());
            VERIFY_IS_NOT_NULL(fixture->manager.TryLookupCore(fixture->contentId));
            VERIFY_IS_FALSE(fixture->tab.ReadOnly());
            // Observe shutdown through the retained connection/counters, not an
            // extra test-owned control reference which could delay destruction.
            fixture->control = nullptr;
            fixture->closeAction = fixture->page->_HandleCloseTabRequested(fixture->tab);
            fixture->closeAction.Completed([fixture](const IAsyncAction& action, AsyncStatus) {
                try { action.GetResults(); fixture->closeResult = S_OK; }
                catch (...) { fixture->closeResult = winrt::to_hresult(); }
                SetEvent(fixture->closeCompleted.get());
            });
        }));
        VERIFY_ARE_EQUAL(static_cast<DWORD>(WAIT_OBJECT_0), WaitForSingleObject(fixture->closeCompleted.get(), 10000));
        VERIFY_SUCCEEDED(fixture->closeResult.load());
        VERIFY_SUCCEEDED(OnUI([fixture]() {
            VERIFY_ARE_EQUAL(0u, fixture->page->NumberOfTabs());
            WEX::Logging::Log::Comment(WEX::Common::NoThrowString().Format(
                L"Actual manual close: windowCloseRequests=%u starts=%u closes=%u retainedContent=%u",
                fixture->closeWindowRequests.load(), fixture->observations->starts.load(),
                fixture->observations->closes.load(), fixture->manager.TryLookupCore(fixture->contentId) ? 1u : 0u));
        }));
        // A real user close of the final tab must follow the peer close path.
        VERIFY_ARE_EQUAL(1u, fixture->closeWindowRequests.load());
        VERIFY_ARE_EQUAL(1u, fixture->observations->closes.load());
        VERIFY_ARE_EQUAL(1u, fixture->observations->starts.load());
        VERIFY_SUCCEEDED(OnUI([fixture]() {
            VERIFY_IS_NULL(fixture->manager.TryLookupCore(fixture->contentId));
        }));
    }
}
