// Copyright (c) The Connector contributors.
// Licensed under the MIT license.
#pragma once
#include <Windows.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <limits>
#include <memory>
#include <stdexcept>
#include <string>
#include <string_view>
#include <unordered_set>
#include <utility>
#include <vector>
#include <json/json.h>

namespace Microsoft::Terminal::SavedCommands
{
    inline constexpr double MinimumWidth = 220.0;
    inline constexpr double MaximumWidth = 600.0;
    struct Command { std::string id, name, text; };
    struct Group { std::string id, name; bool expanded = true; std::vector<Command> commands; };
    struct Library { uint64_t revision = 0; bool visible = true; double width = 300; std::vector<Group> groups; std::vector<Command> ungrouped; };
    struct ConflictError : std::runtime_error { using std::runtime_error::runtime_error; };
    namespace Details
    {
        inline constexpr size_t MaximumFileBytes = 4 * 1024 * 1024;
        inline constexpr size_t MaximumTextBytes = 32768;
        inline constexpr size_t MaximumNameBytes = 512;
        inline constexpr size_t MaximumGroups = 256;
        inline constexpr size_t MaximumCommands = 4096;

        inline bool IsWhitespace(uint32_t codepoint) noexcept
        {
            return codepoint == 0x20 || codepoint == 0xa0 || codepoint == 0x1680 ||
                   (codepoint >= 0x2000 && codepoint <= 0x200a) || codepoint == 0x202f ||
                   codepoint == 0x205f || codepoint == 0x3000;
        }

        // Decode strictly: overlong encodings must not disguise a terminal control.
        inline bool SafeText(std::string_view text) noexcept
        {
            bool nonblank = false;
            for (size_t offset = 0; offset < text.size();)
            {
                const auto first = static_cast<unsigned char>(text[offset++]);
                uint32_t codepoint = first;
                size_t continuation = 0;
                uint32_t minimum = 0;
                if (first >= 0xc2 && first <= 0xdf) { continuation = 1; codepoint &= 0x1f; minimum = 0x80; }
                else if (first >= 0xe0 && first <= 0xef) { continuation = 2; codepoint &= 0x0f; minimum = 0x800; }
                else if (first >= 0xf0 && first <= 0xf4) { continuation = 3; codepoint &= 0x07; minimum = 0x10000; }
                else if (first >= 0x80) { return false; }
                if (continuation > text.size() - offset) return false;
                for (size_t i = 0; i < continuation; ++i)
                {
                    const auto next = static_cast<unsigned char>(text[offset++]);
                    if ((next & 0xc0) != 0x80) return false;
                    codepoint = (codepoint << 6) | (next & 0x3f);
                }
                if (codepoint < minimum || codepoint > 0x10ffff || (codepoint >= 0xd800 && codepoint <= 0xdfff) ||
                    codepoint < 0x20 || (codepoint >= 0x7f && codepoint <= 0x9f) || codepoint == 0x2028 || codepoint == 0x2029)
                    return false;
                nonblank |= !IsWhitespace(codepoint);
            }
            return nonblank;
        }

        [[noreturn]] inline void Invalid(const char* message)
        {
            throw std::runtime_error(std::string("Saved commands: ") + message);
        }

        [[noreturn]] inline void WindowsError(const char* operation, DWORD error = GetLastError())
        {
            throw std::runtime_error(std::string("Saved commands: ") + operation + " (Windows error " + std::to_string(error) + ").");
        }

        class Handle
        {
        public:
            explicit Handle(HANDLE handle = INVALID_HANDLE_VALUE) noexcept : _handle(handle) {}
            Handle(const Handle&) = delete;
            Handle& operator=(const Handle&) = delete;
            ~Handle() { Close(); }
            HANDLE Get() const noexcept { return _handle; }
            bool Valid() const noexcept { return _handle && _handle != INVALID_HANDLE_VALUE; }
            void Close() noexcept
            {
                if (Valid()) CloseHandle(_handle);
                _handle = INVALID_HANDLE_VALUE;
            }
        private:
            HANDLE _handle;
        };

        class Lock
        {
        public:
            explicit Lock(const std::wstring& name) : _handle(CreateMutexW(nullptr, FALSE, name.c_str()))
            {
                if (!_handle.Valid()) WindowsError("cannot open the library lock");
                const auto status = WaitForSingleObject(_handle.Get(), 15000);
                if (status != WAIT_OBJECT_0 && status != WAIT_ABANDONED)
                {
                    if (status == WAIT_TIMEOUT) Invalid("the library is busy in another window. Try again.");
                    WindowsError("cannot acquire the library lock");
                }
            }
            Lock(const Lock&) = delete;
            Lock& operator=(const Lock&) = delete;
            ~Lock() { ReleaseMutex(_handle.Get()); }
        private:
            Handle _handle;
        };

        inline std::wstring LockName(const std::filesystem::path& path)
        {
            const auto spelling = path.wstring();
            const auto length = static_cast<int>(spelling.size());
            std::wstring normalized(spelling.size(), L'\0');
            if (LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_LOWERCASE, spelling.data(), length,
                              normalized.data(), length, nullptr, nullptr, 0) == 0)
                WindowsError("cannot normalize the library path");
            uint64_t hash = 14695981039346656037ull;
            for (const auto code : normalized) { hash ^= static_cast<uint16_t>(code); hash *= 1099511628211ull; }
            // Global spans Windows sessions; the full canonical per-user file path scopes the lock.
            return L"Global\\TheConnector.SavedCommands." + std::to_wstring(hash);
        }

        inline void Fields(const Json::Value& object, std::initializer_list<const char*> fields)
        {
            if (!object.isObject() || object.size() != fields.size()) Invalid("the library has an invalid schema. The file was left unchanged.");
            for (const auto field : fields)
                if (!object.isMember(field)) Invalid("the library has a missing field. The file was left unchanged.");
        }

        inline std::string String(const Json::Value& value)
        {
            if (!value.isString()) Invalid("the library contains a non-text field. The file was left unchanged.");
            return value.asString();
        }

        inline std::vector<Command> ReadCommands(const Json::Value& values)
        {
            if (!values.isArray() || values.size() > MaximumCommands) Invalid("the library contains an invalid command list.");
            std::vector<Command> result;
            result.reserve(values.size());
            for (const auto& value : values)
            {
                Fields(value, { "id", "name", "text" });
                result.push_back({ String(value["id"]), String(value["name"]), String(value["text"]) });
            }
            return result;
        }

        inline Json::Value WriteCommands(const std::vector<Command>& commands)
        {
            Json::Value result{ Json::arrayValue };
            for (const auto& command : commands)
            {
                Json::Value value{ Json::objectValue };
                value["id"] = command.id;
                value["name"] = command.name;
                value["text"] = command.text;
                result.append(std::move(value));
            }
            return result;
        }
    }

    inline bool IsPasteable(std::string_view text) noexcept
    {
        return text.size() <= Details::MaximumTextBytes && Details::SafeText(text);
    }

    inline void Validate(const Library& library)
    {
        using namespace Details;
        if (!std::isfinite(library.width) || library.width < MinimumWidth || library.width > MaximumWidth)
            Invalid("pane width is outside the supported range.");
        if (library.groups.size() > MaximumGroups) Invalid("the library has too many groups.");
        std::unordered_set<std::string> identifiers;
        size_t totalBytes = 0;
        size_t commandCount = 0;
        const auto validateField = [&](const std::string& text, size_t limit, const char* error) {
            if (text.size() > limit || !SafeText(text)) Invalid(error);
            totalBytes += text.size();
            if (totalBytes > MaximumFileBytes) Invalid("the library is too large.");
        };
        const auto validateIdentity = [&](const std::string& id, const std::string& name) {
            validateField(id, 128, "an item has an invalid ID.");
            if (!identifiers.insert(id).second) Invalid("item IDs must be unique.");
            validateField(name, MaximumNameBytes, "names must be nonblank text without control characters (512 UTF-8 bytes maximum).");
        };
        const auto validateCommands = [&](const std::vector<Command>& commands) {
            if (commands.size() > MaximumCommands - commandCount) Invalid("the library has too many commands.");
            commandCount += commands.size();
            for (const auto& command : commands)
            {
                validateIdentity(command.id, command.name);
                validateField(command.text, MaximumTextBytes, "commands must be nonblank single-line text without control characters (32768 UTF-8 bytes maximum).");
            }
        };
        for (const auto& group : library.groups)
        {
            validateIdentity(group.id, group.name);
            validateCommands(group.commands);
        }
        validateCommands(library.ungrouped);
    }

    // Dialogs retain the original item they displayed. A freshly loaded library may
    // merge unrelated edits, but it must not silently restore stale fields or moves.
    // An empty group ID denotes the ungrouped command list.
    inline void EditCommand(Library& library, const Command& original, const std::string& originalGroupId,
                            const Command& replacement, const std::string& destinationGroupId)
    {
        const auto commandsFor = [](Library& value, const std::string& groupId) -> std::vector<Command>& {
            if (groupId.empty()) return value.ungrouped;
            for (auto& group : value.groups)
                if (group.id == groupId) return group.commands;
            throw ConflictError("The command group was removed in another window. Reload the library and try your edit again.");
        };
        const auto& source = commandsFor(library, originalGroupId);
        const auto existing = std::find_if(source.begin(), source.end(), [&](const auto& command) { return command.id == original.id; });
        if (existing == source.end() || existing->name != original.name || existing->text != original.text)
            throw ConflictError("This command was changed, moved, or removed in another window. Reopen the command and try your edit again.");
        if (replacement.id != original.id) Details::Invalid("editing a command cannot change its ID.");
        (void)commandsFor(library, destinationGroupId);
        const auto index = static_cast<size_t>(existing - source.begin());

        // Validate the complete result before publishing it. Allocation, validation,
        // and missing-item failures leave the caller's candidate untouched.
        auto updated = library;
        auto& updatedSource = commandsFor(updated, originalGroupId);
        if (originalGroupId == destinationGroupId)
            updatedSource[index] = replacement;
        else
        {
            commandsFor(updated, destinationGroupId).push_back(replacement);
            updatedSource.erase(updatedSource.begin() + static_cast<std::ptrdiff_t>(index));
        }
        Validate(updated);
        library = std::move(updated);
    }

    inline void RenameGroup(Library& library, const std::string& id, const std::string& originalName,
                            const std::string& replacementName)
    {
        const auto existing = std::find_if(library.groups.begin(), library.groups.end(), [&](const auto& group) { return group.id == id; });
        if (existing == library.groups.end() || existing->name != originalName)
            throw ConflictError("This group was renamed or removed in another window. Reopen the group and try your edit again.");
        const auto index = static_cast<size_t>(existing - library.groups.begin());
        auto updated = library;
        updated.groups[index].name = replacementName;
        Validate(updated);
        library = std::move(updated);
    }

    class Store
    {
    public:
        explicit Store(std::filesystem::path path) :
            _path(std::filesystem::weakly_canonical(std::filesystem::absolute(std::move(path)))),
            _lockName(Details::LockName(_path))
        {
        }

        Library Load() const
        {
            const Details::Lock lock{ _lockName };
            return Read();
        }

        // The caller publishes its candidate only after this returns successfully.
        // A conflict requires reloading and explicitly repeating the user's edit.
        void Save(Library& candidate) const
        {
            Validate(candidate);
            const Details::Lock lock{ _lockName };
            const auto latest = Read(); // Invalid/corrupt files must never become an empty writable library.
            if (candidate.revision != latest.revision)
                throw ConflictError("Saved commands changed in another window. Reload the library and try your edit again.");
            if (candidate.revision == (std::numeric_limits<uint64_t>::max)())
                Details::Invalid("the library revision cannot be advanced.");
            const auto revision = candidate.revision + 1;
            const auto bytes = Serialize(candidate, revision);
            Replace(bytes);
            candidate.revision = revision;
        }

    private:
        Library Read() const
        {
            using namespace Details;
            Handle file{ CreateFileW(_path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                     FILE_ATTRIBUTE_NORMAL, nullptr) };
            if (!file.Valid())
            {
                const auto error = GetLastError();
                if (error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND) return {};
                WindowsError("cannot read the library", error);
            }
            LARGE_INTEGER size{};
            if (!GetFileSizeEx(file.Get(), &size)) WindowsError("cannot read the library size");
            if (size.QuadPart <= 0 || size.QuadPart > static_cast<LONGLONG>(MaximumFileBytes))
                Invalid("the library is empty or too large. The file was left unchanged.");
            std::string bytes(static_cast<size_t>(size.QuadPart), '\0');
            DWORD read = 0;
            if (!ReadFile(file.Get(), bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr)) WindowsError("cannot read the library");
            if (read != bytes.size()) Invalid("the library could not be read completely.");

            Json::CharReaderBuilder builder;
            builder["allowComments"] = false;
            builder["collectComments"] = false;
            builder["allowTrailingCommas"] = false;
            builder["strictRoot"] = true;
            builder["failIfExtra"] = true;
            builder["rejectDupKeys"] = true;
            builder["stackLimit"] = 64;
            std::unique_ptr<Json::CharReader> reader{ builder.newCharReader() };
            Json::Value root;
            std::string errors;
            if (!reader->parse(bytes.data(), bytes.data() + bytes.size(), &root, &errors))
                Invalid("the library contains invalid JSON. The file was left unchanged.");
            Fields(root, { "schemaVersion", "revision", "visible", "width", "groups", "ungrouped" });
            if ((root["schemaVersion"].type() != Json::intValue && root["schemaVersion"].type() != Json::uintValue) || root["schemaVersion"] != 1)
                Invalid("the library schema version is unsupported. The file was left unchanged.");
            if ((root["revision"].type() != Json::intValue && root["revision"].type() != Json::uintValue) || !root["revision"].isUInt64() ||
                !root["visible"].isBool() || !root["width"].isNumeric() || !root["groups"].isArray() || root["groups"].size() > MaximumGroups)
                Invalid("the library has invalid state fields. The file was left unchanged.");
            Library library;
            library.revision = root["revision"].asUInt64();
            library.visible = root["visible"].asBool();
            library.width = root["width"].asDouble();
            for (const auto& value : root["groups"])
            {
                Fields(value, { "id", "name", "expanded", "commands" });
                if (!value["expanded"].isBool()) Invalid("a group has an invalid expanded state.");
                library.groups.push_back({ String(value["id"]), String(value["name"]), value["expanded"].asBool(), ReadCommands(value["commands"]) });
            }
            library.ungrouped = ReadCommands(root["ungrouped"]);
            Validate(library);
            return library;
        }

        static std::string Serialize(const Library& library, uint64_t revision)
        {
            Json::Value root{ Json::objectValue };
            root["schemaVersion"] = 1;
            root["revision"] = static_cast<Json::UInt64>(revision);
            root["visible"] = library.visible;
            root["width"] = library.width;
            root["groups"] = Json::arrayValue;
            for (const auto& group : library.groups)
            {
                Json::Value value{ Json::objectValue };
                value["id"] = group.id;
                value["name"] = group.name;
                value["expanded"] = group.expanded;
                value["commands"] = Details::WriteCommands(group.commands);
                root["groups"].append(std::move(value));
            }
            root["ungrouped"] = Details::WriteCommands(library.ungrouped);
            Json::StreamWriterBuilder builder;
            builder["indentation"] = "  ";
            builder["emitUTF8"] = true;
            auto bytes = Json::writeString(builder, root);
            if (bytes.size() > Details::MaximumFileBytes) Details::Invalid("the encoded library is too large.");
            return bytes;
        }

        void Replace(const std::string& bytes) const
        {
            using namespace Details;
            std::filesystem::create_directories(_path.parent_path());
            static std::atomic<uint64_t> sequence{ 0 };
            std::filesystem::path temporary;
            HANDLE opened = INVALID_HANDLE_VALUE;
            for (int attempt = 0; attempt < 16; ++attempt)
            {
                temporary = _path;
                temporary += L".tmp-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()) + L"-" + std::to_wstring(sequence.fetch_add(1));
                opened = CreateFileW(temporary.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW,
                                     FILE_ATTRIBUTE_NORMAL | FILE_FLAG_WRITE_THROUGH, nullptr);
                if (opened != INVALID_HANDLE_VALUE) break;
                if (GetLastError() != ERROR_FILE_EXISTS) WindowsError("cannot create the replacement library");
            }
            if (opened == INVALID_HANDLE_VALUE) Invalid("cannot create a unique replacement library.");
            struct Cleanup
            {
                const std::filesystem::path& path;
                ~Cleanup() { DeleteFileW(path.c_str()); }
            } cleanup{ temporary };
            Handle file{ opened };
            DWORD written = 0;
            if (!WriteFile(file.Get(), bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr)) WindowsError("cannot write the replacement library");
            if (written != bytes.size()) Invalid("the replacement library could not be written completely.");
            if (!FlushFileBuffers(file.Get())) WindowsError("cannot flush the replacement library");
            file.Close();
            if (!ReplaceFileW(_path.c_str(), temporary.c_str(), nullptr, 0, nullptr, nullptr))
            {
                const auto error = GetLastError();
                if (error != ERROR_FILE_NOT_FOUND) WindowsError("cannot replace the library; the previous library was preserved", error);
                if (!MoveFileExW(temporary.c_str(), _path.c_str(), MOVEFILE_WRITE_THROUGH))
                    WindowsError("cannot install the new library");
            }
        }

        std::filesystem::path _path;
        std::wstring _lockName;
    };
}
