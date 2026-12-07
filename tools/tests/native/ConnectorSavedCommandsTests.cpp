// Copyright (c) The Connector contributors.
// Licensed under the MIT license.
#include <Windows.h>
#include <algorithm>
#include <filesystem>
#include <fstream>
#include <functional>
#include <iostream>
#include <limits>
#include <stdexcept>
#include <string>
#include <vector>
#include "ConnectorSavedCommands.h"

using namespace Microsoft::Terminal::SavedCommands;
namespace fs = std::filesystem;

namespace
{
    void Require(bool value, const char* message)
    {
        if (!value) throw std::runtime_error(message);
    }

    template<typename T = std::exception, typename F>
    void Rejects(F&& action, const char* message)
    {
        try { action(); }
        catch (const T&) { return; }
        throw std::runtime_error(message);
    }

    std::string Read(const fs::path& path)
    {
        std::ifstream stream{ path, std::ios::binary };
        return { std::istreambuf_iterator<char>{ stream }, std::istreambuf_iterator<char>{} };
    }

    void Write(const fs::path& path, const std::string& data)
    {
        std::ofstream stream{ path, std::ios::binary | std::ios::trunc };
        stream << data;
        Require(static_cast<bool>(stream), "Fixture write failed");
    }

    Library Example()
    {
        Library library;
        library.visible = false;
        library.width = 384.5;
        library.groups = {
            { "group-a", u8"Diagnostics 日本語", false, {
                { "command-a", u8"Disk café", u8"  printf '%s' '日本語 🛰'  " },
                { "command-b", "List", "ls -la" } } },
            { "group-empty", "Empty", true, {} }
        };
        library.ungrouped = { { "command-c", "Current directory", "pwd" } };
        return library;
    }

    void MissingStartsEmpty(const fs::path& path)
    {
        const auto value = Store{ path }.Load();
        Require(value.revision == 0 && value.groups.empty() && value.ungrouped.empty(), "Missing store must start empty");
        Require(value.visible && value.width == 300, "Missing store must use pane defaults");
        Require(!fs::exists(path), "Loading a missing store must not create a library");
    }

    void RoundTrip(const fs::path& path)
    {
        auto value = Example();
        Store{ path }.Save(value);
        Require(value.revision == 1, "Successful save must update caller revision");
        const auto actual = Store{ path }.Load();
        Require(actual.revision == 1 && !actual.visible && actual.width == 384.5, "Pane state/revision did not persist");
        Require(actual.groups.size() == 2 && actual.groups[1].id == "group-empty" && actual.groups[1].commands.empty(), "Empty groups or group order lost");
        Require(actual.groups[0].name == u8"Diagnostics 日本語" && !actual.groups[0].expanded, "Unicode/expanded group state lost");
        Require(actual.groups[0].commands.size() == 2 && actual.groups[0].commands[1].id == "command-b", "Command order lost");
        Require(actual.groups[0].commands[0].text == u8"  printf '%s' '日本語 🛰'  ", "Command text changed during persistence");
        Require(actual.ungrouped.size() == 1 && actual.ungrouped[0].text == "pwd", "Ungrouped commands lost");
    }

    void MutationsPersist(const fs::path& path)
    {
        Store store{ path };
        auto value = Example();
        store.Save(value);
        value.groups[0].name = "Renamed";
        auto moved = value.groups[0].commands[0];
        moved.name = "Edited";
        moved.text = "df -h";
        value.groups[0].commands.erase(value.groups[0].commands.begin());
        value.groups[1].commands.push_back(moved);
        std::swap(value.groups[0], value.groups[1]);
        value.ungrouped.clear();
        store.Save(value);
        const auto actual = store.Load();
        Require(actual.revision == 2 && actual.groups[0].id == "group-empty", "Reorder did not persist");
        Require(actual.groups[0].commands[0].id == "command-a" && actual.groups[0].commands[0].name == "Edited" && actual.groups[0].commands[0].text == "df -h", "Move/edit did not persist");
        Require(actual.groups[1].name == "Renamed" && actual.groups[1].commands.size() == 1 && actual.ungrouped.empty(), "Rename/delete did not persist");
        value.groups.erase(value.groups.begin() + 1);
        store.Save(value);
        Require(store.Load().groups.size() == 1, "Group deletion did not persist");
    }

    void UnsafeInputRejected(const fs::path& path)
    {
        Require(IsPasteable("echo a; echo b") && IsPasteable(u8"echo '日本語'"), "Safe command text rejected");
        std::vector<std::string> invalid{ "", "   ", u8"　 ", "echo a\n", "echo a\r", "echo\ta", "echo\x1b[31m", std::string("echo\0x", 6), "echo\x7f", u8"echo\u0085x", u8"echo\u009bx", u8"echo\u2028x", u8"echo\u2029x", "\xc0\x8a", "\xed\xa0\x80", "\xf4\x90\x80\x80", "\x80", "\xf0\x9f" };
        for (int code = 0; code < 32; ++code) invalid.push_back(std::string("echo") + static_cast<char>(code));
        for (int code = 0x80; code < 0xa0; ++code) invalid.push_back(std::string("echo\xc2") + static_cast<char>(code));
        for (const auto& text : invalid)
        {
            Require(!IsPasteable(text), "Unsafe terminal control or blank command accepted");
            auto value = Example();
            value.groups[0].commands[0].text = text;
            Rejects([&] { Store{ path }.Save(value); }, "Unsafe text saved");
            Require(value.revision == 0 && !fs::exists(path), "Rejected text changed persistent state");
        }
    }

    void ModelValidation(const fs::path& path)
    {
        const std::vector<std::function<void(Library&)>> invalid{
            [](auto& value) { value.groups[0].name = " "; },
            [](auto& value) { value.ungrouped[0].name = "\n"; },
            [](auto& value) { value.ungrouped[0].id = ""; },
            [](auto& value) { value.ungrouped[0].id = "command-a"; },
            [](auto& value) { value.groups[1].id = "group-a"; },
            [](auto& value) { value.groups[1].id = "command-a"; },
            [](auto& value) { value.width = 0; },
            [](auto& value) { value.width = 100000; },
            [](auto& value) { value.width = std::numeric_limits<double>::quiet_NaN(); },
            [](auto& value) { value.width = std::numeric_limits<double>::infinity(); },
            [](auto& value) { value.ungrouped[0].text = std::string(1024 * 1024, 'x'); },
            [](auto& value) { value.groups[0].name = std::string(4096, 'x'); },
            [](auto& value) { value.groups[0].id = std::string(4096, 'x'); },
            [](auto& value) {
                for (int i = 0; i < 300; ++i) value.groups.push_back({ "extra-group-" + std::to_string(i), "Group", true, {} });
            },
            [](auto& value) {
                for (int i = 0; i < 5000; ++i) value.ungrouped.push_back({ "extra-command-" + std::to_string(i), "Command", "pwd" });
            },
            [](auto& value) {
                for (int i = 0; i < 200; ++i) value.ungrouped.push_back({ "large-command-" + std::to_string(i), "Command", std::string(32768, 'x') });
            }
        };
        for (const auto& mutate : invalid)
        {
            auto value = Example();
            mutate(value);
            Rejects([&] { Validate(value); }, "Invalid model validated");
            Rejects([&] { Store{ path }.Save(value); }, "Invalid model saved");
        }
        Require(!fs::exists(path), "Validation failures created store");
        auto boundaries = Example();
        boundaries.width = MinimumWidth;
        Validate(boundaries);
        boundaries.width = MaximumWidth;
        Validate(boundaries);
    }

    void CorruptFilesPreserved(const fs::path& path)
    {
        auto value = Example();
        Store{ path }.Save(value);
        const auto valid = Read(path);
        std::vector<std::string> invalid{ "{broken", "null", "[]", "{}", valid + " trailing", std::string(5 * 1024 * 1024, 'x') };
        Json::Value json;
        Json::Reader reader;
        Require(reader.parse(valid, json), "Cannot parse valid fixture");
        Json::StreamWriterBuilder writer;
        for (const auto& mutate : std::vector<std::function<void(Json::Value&)>>{
            [](auto& v) { v["schemaVersion"] = 99; },
            [](auto& v) { v["schemaVersion"] = 1.0; },
            [](auto& v) { v["revision"] = "1"; },
            [](auto& v) { v["revision"] = -1; },
            [](auto& v) { v["revision"] = 1.5; },
            [](auto& v) { v["visible"] = 1; },
            [](auto& v) { v["width"] = "300"; },
            [](auto& v) { v["groups"] = Json::objectValue; },
            [](auto& v) { v["groups"][0]["expanded"] = "yes"; },
            [](auto& v) { v["groups"][0]["commands"][0]["text"] = "echo\nsubmit"; },
            [](auto& v) { v["ungrouped"][0]["id"] = "command-a"; },
            [](auto& v) { v.removeMember("ungrouped"); }
        })
        {
            auto changed = json;
            mutate(changed);
            invalid.push_back(Json::writeString(writer, changed));
        }
        invalid.push_back("{\"schemaVersion\":1," + valid.substr(1));
        for (const auto& bytes : invalid)
        {
            Write(path, bytes);
            Rejects([&] { (void)Store{ path }.Load(); }, "Corrupt store loaded as usable library");
            auto candidate = Example();
            Rejects([&] { Store{ path }.Save(candidate); }, "Corrupt store overwritten");
            Require(Read(path) == bytes && candidate.revision == 0, "Corrupt library bytes were changed");
        }
    }

    void StaleWriterRejected(const fs::path& path)
    {
        Store first{ path }, second{ path };
        auto a = first.Load();
        auto b = second.Load();
        a.ungrouped.push_back({ "first", "First", "pwd" });
        first.Save(a);
        b.ungrouped.push_back({ "second", "Second", "ls" });
        Rejects<ConflictError>([&] { second.Save(b); }, "Stale writer overwrote another window");
        Require(b.revision == 0 && first.Load().ungrouped[0].id == "first", "Conflict changed candidate or disk");
        b = second.Load();
        b.ungrouped.push_back({ "second", "Second", "ls" });
        second.Save(b);
        Require(first.Load().ungrouped.size() == 2 && b.revision == 2, "Reloaded writer could not save");
    }

    void FailedReplacePreservesPrevious(const fs::path& path)
    {
        Store store{ path };
        auto value = Example();
        store.Save(value);
        const auto before = Read(path);
        HANDLE held = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        Require(held != INVALID_HANDLE_VALUE, "Cannot hold fixture file");
        value.groups.clear();
        bool failed = false;
        try { store.Save(value); } catch (const std::exception&) { failed = true; }
        CloseHandle(held);
        Require(failed, "A replacement with denied delete sharing unexpectedly succeeded");
        Require(value.revision == 1 && Read(path) == before, "Failed save altered revision or prior library");
        size_t files = 0;
        for (const auto& entry : fs::directory_iterator(path.parent_path())) { (void)entry; ++files; }
        Require(files == 1, "Failed save left temporary files");
    }

    void StaleCommandDialogRejected(const fs::path& path)
    {
        Store store{ path };
        auto peer = Example();
        store.Save(peer);
        const auto original = peer.groups[0].commands[0];
        auto renamed = original;
        renamed.name = "Renamed in stale dialog";
        peer.groups[0].commands[0].text = "df -h";
        store.Save(peer);
        auto latest = store.Load();
        Rejects<ConflictError>([&] { EditCommand(latest, original, "group-a", renamed, "group-a"); }, "Stale rename restored an older command body");
        Require(latest.groups[0].commands[0].text == "df -h" && latest.groups[0].commands[0].name == original.name, "Rejected edit mutated latest command");
        store.Save(latest);
        Require(store.Load().groups[0].commands[0].text == "df -h", "Stale text reached persistence");

        peer = latest;
        const auto beforeMove = peer.groups[0].commands[0];
        peer.groups[1].commands.push_back(beforeMove);
        peer.groups[0].commands.erase(peer.groups[0].commands.begin());
        store.Save(peer);
        latest = store.Load();
        Rejects<ConflictError>([&] { EditCommand(latest, beforeMove, "group-a", beforeMove, ""); }, "A stale dialog moved a command from its new group");
        Require(latest.groups[1].commands.size() == 1 && latest.ungrouped.size() == 1, "Rejected stale move mutated the library");
    }

    void UnrelatedEditsMergeWithoutReordering(const fs::path& path)
    {
        Store store{ path };
        auto peer = Example();
        store.Save(peer);
        const auto original = peer.groups[0].commands[0];
        peer.ungrouped[0].text = "pwd -P";
        store.Save(peer);
        auto latest = store.Load();
        auto replacement = original;
        replacement.name = "Edited safely";
        replacement.text = "df -h";
        EditCommand(latest, original, "group-a", replacement, "group-a");
        store.Save(latest);
        latest = store.Load();
        Require(latest.groups[0].commands[0].id == "command-a" && latest.groups[0].commands[0].text == "df -h" && latest.groups[0].commands[1].id == "command-b", "Editing a command changed its index or lost its text");
        Require(latest.ungrouped[0].text == "pwd -P", "Unrelated peer edit was overwritten");
        EditCommand(latest, replacement, "group-a", replacement, "");
        store.Save(latest);
        latest = store.Load();
        Require(latest.groups[0].commands.size() == 1 && latest.groups[0].commands[0].id == "command-b" && latest.ungrouped[1].id == "command-a", "Move did not remove source and append to destination");
    }

    void InvalidEditLeavesCandidateUnchanged(const fs::path& path)
    {
        auto library = Example();
        Store store{ path };
        store.Save(library);
        const auto original = library.groups[0].commands[0];
        Rejects<ConflictError>([&] { EditCommand(library, original, "group-a", original, "missing-group"); }, "Missing destination was accepted");
        auto replacement = original;
        replacement.id = "different-id";
        Rejects([&] { EditCommand(library, original, "group-a", replacement, "group-a"); }, "Edit changed a command identity");
        replacement = original;
        replacement.text = "echo\nsubmit";
        Rejects([&] { EditCommand(library, original, "group-a", replacement, "group-a"); }, "Edit accepted a terminal control");
        Require(library.groups[0].commands.size() == 2 && library.groups[0].commands[0].id == "command-a" && library.groups[0].commands[0].text == original.text, "Rejected edit changed the candidate");
        Require(library.groups[1].commands.empty() && library.ungrouped.size() == 1, "Rejected edit changed group membership");
    }

    void GroupRenameRejectsStaleDialogs(const fs::path& path)
    {
        Store store{ path };
        auto peer = Example();
        store.Save(peer);
        const auto originalName = peer.groups[0].name;
        RenameGroup(peer, "group-a", originalName, "Peer rename");
        store.Save(peer);
        auto latest = store.Load();
        Rejects<ConflictError>([&] { RenameGroup(latest, "group-a", originalName, "Stale rename"); }, "Stale group rename overwrote a peer rename");
        Rejects<ConflictError>([&] { RenameGroup(latest, "removed-group", "Old name", "New name"); }, "Missing group rename was accepted");
        Rejects([&] { RenameGroup(latest, "group-a", "Peer rename", " "); }, "Blank group rename was accepted");
        Require(latest.groups[0].name == "Peer rename", "Rejected rename changed the candidate");
        RenameGroup(latest, "group-empty", "Empty", "Other group");
        store.Save(latest);
        Require(store.Load().groups[1].name == "Other group" && store.Load().groups[0].name == "Peer rename", "Unrelated group rename did not merge");
    }

    void RevisionOverflowPreservesPrevious(const fs::path& path)
    {
        auto value = Example();
        Store store{ path };
        store.Save(value);
        Json::Value json;
        Json::Reader reader;
        Require(reader.parse(Read(path), json), "Cannot parse revision fixture");
        json["revision"] = (std::numeric_limits<Json::UInt64>::max)();
        Json::StreamWriterBuilder writer;
        const auto bytes = Json::writeString(writer, json);
        Write(path, bytes);
        value = store.Load();
        Rejects([&] { store.Save(value); }, "Revision overflow was accepted");
        Require(value.revision == (std::numeric_limits<uint64_t>::max)() && Read(path) == bytes, "Revision overflow altered the library");
    }

    int ChildWriter(int argc, wchar_t** argv)
    {
        if (argc != 6) return 90;
        try
        {
            Store store{ argv[2] };
            auto value = store.Load();
            HANDLE ready = OpenEventW(EVENT_MODIFY_STATE, FALSE, argv[3]);
            HANDLE go = OpenEventW(SYNCHRONIZE, FALSE, argv[4]);
            if (!ready || !go) return 91;
            SetEvent(ready);
            const auto wait = WaitForSingleObject(go, 15000);
            CloseHandle(ready);
            CloseHandle(go);
            if (wait != WAIT_OBJECT_0) return 92;
            const auto name = std::string(1, static_cast<char>(argv[5][0]));
            value.ungrouped.push_back({ name, name, "pwd" });
            try { store.Save(value); } catch (const ConflictError&) { return 2; }
            return 0;
        }
        catch (...) { return 93; }
    }

    void SimultaneousProcesses(const fs::path& path)
    {
        wchar_t executable[32768]{};
        Require(GetModuleFileNameW(nullptr, executable, 32768) != 0, "Cannot locate test executable");
        const auto prefix = L"Local\\ConnectorSavedCommandTest-" + std::to_wstring(GetCurrentProcessId());
        const auto goName = prefix + L"-go";
        HANDLE go = CreateEventW(nullptr, TRUE, FALSE, goName.c_str());
        HANDLE ready[2]{};
        PROCESS_INFORMATION processes[2]{};
        for (int i = 0; i < 2; ++i)
        {
            const auto readyName = prefix + L"-ready-" + std::to_wstring(i);
            ready[i] = CreateEventW(nullptr, TRUE, FALSE, readyName.c_str());
            auto command = L"\"" + std::wstring(executable) + L"\" --child \"" + path.wstring() + L"\" \"" + readyName + L"\" \"" + goName + L"\" " + std::to_wstring(i);
            STARTUPINFOW startup{};
            startup.cb = sizeof(startup);
            Require(CreateProcessW(executable, command.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &processes[i]) != FALSE, "Cannot start simultaneous writer");
            CloseHandle(processes[i].hThread);
        }
        Require(WaitForMultipleObjects(2, ready, TRUE, 15000) == WAIT_OBJECT_0, "Writers failed to load their common revision");
        SetEvent(go);
        DWORD codes[2]{};
        for (int i = 0; i < 2; ++i)
        {
            Require(WaitForSingleObject(processes[i].hProcess, 15000) == WAIT_OBJECT_0, "Writer did not terminate");
            GetExitCodeProcess(processes[i].hProcess, &codes[i]);
            CloseHandle(processes[i].hProcess);
            CloseHandle(ready[i]);
        }
        CloseHandle(go);
        Require((codes[0] == 0 && codes[1] == 2) || (codes[0] == 2 && codes[1] == 0), "Concurrent writers must produce one save and one conflict");
        const auto actual = Store{ path }.Load();
        Require(actual.revision == 1 && actual.ungrouped.size() == 1, "Concurrent persistence lost its revision contract");
    }
}

int wmain(int argc, wchar_t** argv)
{
    if (argc > 1 && std::wstring_view(argv[1]) == L"--child") return ChildWriter(argc, argv);
    if (argc != 2) return 94;
    const auto outputRoot = fs::weakly_canonical(fs::absolute(argv[1]));
    const fs::path run = outputRoot / (L"run-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()));
    const std::vector<std::pair<const char*, std::function<void(const fs::path&)>>> tests{
        { "missing file starts empty", MissingStartsEmpty },
        { "Unicode, group order, empty groups and pane state round-trip", RoundTrip },
        { "rename, move, edit, reorder and delete persist", MutationsPersist },
        { "unsafe terminal controls and malformed UTF-8 rejected", UnsafeInputRejected },
        { "invalid identities, names, sizes and widths rejected", ModelValidation },
        { "corrupt and unsupported libraries are preserved", CorruptFilesPreserved },
        { "stale window cannot overwrite a newer library", StaleWriterRejected },
        { "failed atomic replacement preserves prior data", FailedReplacePreservesPrevious },
        { "stale command dialogs cannot undo peer edits or moves", StaleCommandDialogRejected },
        { "unrelated edits merge and command order is preserved", UnrelatedEditsMergeWithoutReordering },
        { "invalid edits leave the candidate unchanged", InvalidEditLeavesCandidateUnchanged },
        { "group rename rejects stale dialogs and merges unrelated edits", GroupRenameRejectsStaleDialogs },
        { "revision overflow preserves prior data", RevisionOverflowPreservesPrevious },
        { "independent processes serialize compare-and-save", SimultaneousProcesses }
    };
    int failures = 0;
    for (size_t i = 0; i < tests.size(); ++i)
    {
        const auto directory = run / std::to_wstring(i);
        fs::create_directories(directory);
        try { tests[i].second(directory / L"saved-commands.json"); std::cout << "PASS: " << tests[i].first << '\n'; }
        catch (const std::exception& error) { ++failures; std::cerr << "FAIL: " << tests[i].first << ": " << error.what() << '\n'; }
    }
    // Only remove the uniquely created test run beneath the caller's artifact directory.
    Require(fs::weakly_canonical(run).parent_path() == outputRoot, "Test cleanup escaped its artifact directory");
    fs::remove_all(run);
    std::cout << tests.size() - failures << "/" << tests.size() << " native saved-command tests passed\n";
    return failures ? 1 : 0;
}
