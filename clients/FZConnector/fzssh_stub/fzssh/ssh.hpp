#ifndef FZSSH_STUB_SSH_HPP
#define FZSSH_STUB_SSH_HPP

// Stub fzssh headers for building FileZilla UI without the real fzssh library.
// Provides minimal type definitions so non-SFTP code compiles.

#include <cstdint>
#include <string>
#include <string_view>
#include <vector>
#include <memory>

using namespace std::literals;

namespace fz::ssh {

struct algorithm_info {
    std::string kex_;
    std::string cipher_c2s_;
    std::string cipher_s2c_;
    std::string mac_c2s_;
    std::string mac_s2c_;
    std::string hostkey_signature_;
};

struct keyboard_interactive_prompt {
    std::string prompt_;
    bool echo_{false};
};

using keyboard_interactive_prompts = std::vector<keyboard_interactive_prompt>;

enum class hash_algorithm { sha256, sha512 };

class public_key {
public:
    virtual ~public_key() = default;
    std::string fingerprint(hash_algorithm, bool) const { return {}; }
    std::string fingerprint() const { return {}; }
    std::string pubkey_blob() const { return {}; }
    std::string name() const { return {}; }
    std::string comment_;
};

struct private_key {};

struct private_key_info {
    std::string comment;
    std::unique_ptr<private_key> key;
};

class session {};

struct client_parameters {
    bool single_channel_{};
    std::string softwareversion_;
};

enum class channel_type { direct_tcpip, subsystem };

class client {
public:
    template<typename... Args>
    client(Args&&...) {}
    void hostkey_decision(bool) {}
    void auth_with_password(std::string const&) {}
};

class agent_connection {
public:
    template<typename... Args>
    agent_connection(Args&&...) {}
};

// Events
struct hostkey_verification_event {};
struct session_done_event {};
struct auth_requested_event {};
struct auth_done_event {};
struct auth_public_key_okay_event {};
struct auth_signature_failure_event {};
struct auth_keyboard_interactive_prompt_event {};
struct available_keys_event {};

inline bool known_algorithm(std::string_view const&, std::string_view const&) { return true; }
inline void add_algorithm(std::string&, std::string const&) {}

template<typename T>
inline std::unique_ptr<public_key> load_public_key(std::string const&, T&&) { return {}; }

template<typename T1, typename T2>
inline std::vector<std::unique_ptr<public_key>> load_public_keys(T1&&, T2&&) { return {}; }

template<typename T1, typename T2, typename T3>
inline std::vector<private_key_info> load_private_key_infos(T1&&, T2&&, T3&&) { return {}; }

inline std::string get_version_string() { return "stub-no-ssh"; }

namespace sftp {

enum class status_code { SSH_FX_OK, SSH_FX_EOF };

struct attributes {
    uint64_t size{};
    uint32_t permissions{};
    uint32_t flags{};
};

struct entry {
    std::string name;
    attributes attrs;
};

enum class file_flags : uint32_t {
    SSH_FXF_READ = 0x01,
    SSH_FXF_WRITE = 0x02,
    SSH_FXF_CREAT = 0x08,
    SSH_FXF_TRUNC = 0x10
};
inline file_flags operator|(file_flags a, file_flags b) { return static_cast<file_flags>(static_cast<uint32_t>(a)|static_cast<uint32_t>(b)); }
inline file_flags& operator|=(file_flags& a, file_flags b) { a = a | b; return a; }

enum class continuation { next, done };

struct outbuf_empty_event {};

class response_handler {
public:
    virtual ~response_handler() = default;
    virtual continuation process_status(status_code, std::string_view) { return continuation::next; }
    virtual continuation process_name(entry&, bool) { return continuation::next; }
    virtual continuation process_attributes(attributes&) { return continuation::next; }
    virtual continuation do_process_status(status_code, std::wstring_view) { return continuation::next; }
};

class sftp_client {
public:
    template<typename... Args>
    sftp_client(Args&&...) {}
};

inline std::string to_string(status_code) { return "stub"; }

} // namespace sftp
} // namespace fz::ssh

#endif
