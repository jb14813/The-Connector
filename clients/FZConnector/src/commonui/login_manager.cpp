#include "login_manager.h"

#include <algorithm>

#include "../include/notification.h"

std::list<login_manager::t_passwordcache>::iterator login_manager::FindItem(CServer const& server)
{
	return std::find_if(m_passwordCache.begin(), m_passwordCache.end(), [&](t_passwordcache const& item)
		{
			return item.host == server.GetHost() && item.port == server.GetPort() && item.user == server.GetUser();
		}
	);
}

bool login_manager::GetPassword(Site & site, bool silent)
{
	bool const needsUser = ProtocolHasUser(site.server.GetProtocol()) && site.server.GetUser().empty() && (site.credentials.logonType_ == LogonType::ask || site.credentials.logonType_ == LogonType::interactive);

	if (site.credentials.logonType_ != LogonType::ask && !needsUser) {
		return true;
	}

	auto it = FindItem(site.server);
	if (it != m_passwordCache.end()) {
		site.credentials.SetPass(it->password);
		return true;
	}

	if (!silent) {
		return query_credentials(site, true);
	}

	return false;
}

void login_manager::CachedPasswordFailed(CServer const& server)
{
	auto it = FindItem(server);
	if (it != m_passwordCache.end()) {
		m_passwordCache.erase(it);
	}
}

void login_manager::RememberPassword(Site & site)
{
	if (site.credentials.logonType_ == LogonType::anonymous) {
		return;
	}

	auto it = FindItem(site.server);
	if (it != m_passwordCache.end()) {
		it->password = site.credentials.GetPass();
	}
	else {
		t_passwordcache entry;
		entry.host = site.server.GetHost();
		entry.port = site.server.GetPort();
		entry.user = site.server.GetUser();
		entry.password = site.credentials.GetPass();
		m_passwordCache.push_back(entry);
	}
}

std::optional<std::string> keyfile_password_manager::get_password(Site const& site, std::string const& file, std::string const& fingerprint, std::string const& comment, bool silent)
{
	if (!file.empty() || !fingerprint.empty()) {
		auto it = passwords_.find(entry{file, fingerprint});
		if (it != passwords_.end()) {
			return it->second;
		}
	}

	if (silent) {
		return {};
	}

	bool remember{};
	auto pw = query_password(site, file, fingerprint, comment, remember);
	if (pw && remember && (!file.empty() || !fingerprint.empty())) {
		passwords_[entry{file, fingerprint}] = *pw;
	}

	return pw;
}

void keyfile_password_manager::clear_password(std::string const& file, std::string const& fingerprint)
{
	passwords_.erase(entry{file, fingerprint});
}

