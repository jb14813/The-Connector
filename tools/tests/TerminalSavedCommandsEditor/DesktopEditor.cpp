// Copyright (c) The Connector contributors. Licensed under the MIT license.
#include <windows.h>
#undef GetCurrentTime
#include <windows.ui.xaml.hosting.desktopwindowxamlsource.h>
#include <winrt/Windows.UI.Xaml.Hosting.h>
#include <winrt/Windows.UI.Xaml.Automation.Peers.h>
#include <winrt/Windows.UI.Xaml.Automation.Provider.h>
#include "../../native-terminal-app/overlay/TerminalApp/ConnectorSavedCommandsEditor.h"
#include <cstdio>
#include <stdexcept>

using namespace winrt;
using namespace Windows::UI::Xaml;
using namespace Windows::UI::Xaml::Controls;
using namespace Windows::UI::Xaml::Hosting;

static Button FindButton(const DependencyObject& node, const hstring& text)
{
    if (const auto button = node.try_as<Button>(); button && unbox_value_or<hstring>(button.Content(), {}) == text) return button;
    for (int i = 0; i < Media::VisualTreeHelper::GetChildrenCount(node); ++i)
        if (const auto found = FindButton(Media::VisualTreeHelper::GetChild(node, i), text)) return found;
    return nullptr;
}

static void Type(const std::wstring& text)
{
    std::vector<INPUT> keys;
    for (const auto character : text)
    {
        const auto mapping = VkKeyScanW(character);
        if (mapping == -1 || (mapping & 0xff00)) throw std::runtime_error("Use the ASCII keyboard fixture layout.");
        INPUT key{};
        key.type = INPUT_KEYBOARD;
        key.ki.wVk = static_cast<WORD>(mapping);
        keys.push_back(key);
        key.ki.dwFlags = KEYEVENTF_KEYUP;
        keys.push_back(key);
    }
    if (SendInput(static_cast<UINT>(keys.size()), keys.data(), sizeof(INPUT)) != keys.size()) throw std::runtime_error("Keyboard injection failed.");
}

static void RunCase(bool command, bool cancel)
{
    WNDCLASSW cls{};
    cls.lpszClassName = L"ConnectorSavedCommandsEditorTest";
    cls.lpfnWndProc = DefWindowProcW;
    cls.hInstance = GetModuleHandleW(nullptr);
    RegisterClassW(&cls);
    const auto window = CreateWindowW(cls.lpszClassName, L"Saved command input test", WS_OVERLAPPEDWINDOW | WS_VISIBLE,
        200, 200, 740, 560, nullptr, nullptr, cls.hInstance, nullptr);
    if (!window) throw std::runtime_error("Test window creation failed.");
    DesktopWindowXamlSource source;
    const auto interop = source.as<IDesktopWindowXamlSourceNative2>();
    check_hresult(interop->AttachToWindow(window));
    HWND island{};
    check_hresult(interop->get_WindowHandle(&island));
    SetWindowPos(island, nullptr, 0, 0, 720, 520, SWP_SHOWWINDOW);
    Grid root;
    source.Content(root);
    StackPanel form;
    TextBox name, text;
    name.Header(box_value(command ? L"Name" : L"Folder name"));
    text.Header(box_value(L"Command"));
    text.AcceptsReturn(false);
    form.Children().Append(name);
    if (command) form.Children().Append(text);
    const std::wstring expectedName = command ? L"example command" : L"example folder";
    const std::wstring expectedText = L"printf hello";
    Windows::Foundation::IAsyncOperation<ContentDialogResult> operation{nullptr};
    const auto start = GetTickCount64();
    auto stageStart = start;
    int stage = 0;
    SetTimer(window, 1, 25, nullptr);
    MSG message{};
    bool completed = false;
    while (GetMessageW(&message, nullptr, 0, 0) > 0)
    {
        if (GetTickCount64() - start > 10000) throw std::runtime_error("Desktop editor keyboard test timed out.");
        if (message.message == WM_TIMER)
        {
            if (stage == 0 && root.ActualWidth() > 0)
            {
                operation = TerminalApp::implementation::ShowSavedCommandsEditor(root, command ? L"Add command" : L"New folder", form);
                stage = 1;
            }
            else if (stage == 1 && name.ActualWidth() > 0)
            {
                const auto foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), nullptr);
                const auto attached = AttachThreadInput(GetCurrentThreadId(), foregroundThread, TRUE);
                SetForegroundWindow(window);
                SetFocus(island);
                if (attached) AttachThreadInput(GetCurrentThreadId(), foregroundThread, FALSE);
                source.NavigateFocus(XamlSourceFocusNavigationRequest{XamlSourceFocusNavigationReason::Restore});
                if (!name.Focus(FocusState::Keyboard)) throw std::runtime_error("Name field did not accept focus.");
                stageStart = GetTickCount64();
                stage = 2;
            }
            else if (stage == 2 && GetTickCount64() - stageStart > 150)
            {
                DWORD foregroundPid{};
                GetWindowThreadProcessId(GetForegroundWindow(), &foregroundPid);
                if (foregroundPid != GetCurrentProcessId()) throw std::runtime_error("BLOCKED: another application has focus; no keys sent.");
                Type(expectedName);
                stage = 3;
            }
            else if (stage == 3 && name.Text() == expectedName)
            {
                if (command)
                {
                    if (!text.Focus(FocusState::Keyboard)) throw std::runtime_error("Command field did not accept focus.");
                    stageStart = GetTickCount64();
                    stage = 4;
                }
                else stage = 6;
            }
            else if (stage == 4 && GetTickCount64() - stageStart > 150)
            {
                DWORD foregroundPid{};
                GetWindowThreadProcessId(GetForegroundWindow(), &foregroundPid);
                if (foregroundPid != GetCurrentProcessId()) throw std::runtime_error("BLOCKED: focus changed; no keys sent.");
                Type(expectedText);
                stage = 5;
            }
            else if (stage == 5 && text.Text() == expectedText) stage = 6;
            else if (stage == 6)
            {
                const auto button = FindButton(root, cancel ? L"Cancel" : L"Save");
                if (!button) throw std::runtime_error("Editor action button missing.");
                const Automation::Peers::ButtonAutomationPeer peer{button};
                peer.GetPattern(Automation::Peers::PatternInterface::Invoke).as<Automation::Provider::IInvokeProvider>().Invoke();
                stage = 7;
            }
            else if (stage == 7 && operation.Status() == Windows::Foundation::AsyncStatus::Completed)
            {
                if (operation.GetResults() != (cancel ? ContentDialogResult::None : ContentDialogResult::Primary) || root.Children().Size())
                    throw std::runtime_error("Editor result or cleanup differs.");
                completed = true;
                break;
            }
        }
        BOOL processed = false;
        check_hresult(interop->PreTranslateMessage(&message, &processed));
        if (!processed) { TranslateMessage(&message); DispatchMessageW(&message); }
    }
    source.Close();
    DestroyWindow(window);
    if (!completed) throw std::runtime_error("Test window closed before completion.");
    std::printf("PASS desktop %s keyboard entry and %s\n", command ? "command" : "folder", cancel ? "cancel" : "save");
}

int wmain()
{
    try
    {
        init_apartment(apartment_type::single_threaded);
        const auto manager = WindowsXamlManager::InitializeForCurrentThread();
        for (const bool command : {false, true}) for (const bool cancel : {false, true}) RunCase(command, cancel);
        manager.Close();
        return 0;
    }
    catch (const std::exception& error) { std::printf("FAIL %s\n", error.what()); return 1; }
    catch (const hresult_error& error) { std::printf("FAIL %08X %s\n", static_cast<unsigned>(error.code()), to_string(error.message()).c_str()); return 1; }
}
