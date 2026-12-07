#include "fzconnector.h"
#include "loginmanager.h"
#include "dialogex.h"
#include "fzconnectorapp.h"
#include "Options.h"
#include "textctrlex.h"

bool CLoginManager::query_credentials(Site & site, bool canRemember)
{
	bool needs_user{};
	bool needs_pass{};

	wxString title;
	wxString header;
	if (site.server.GetUser().empty() && ProtocolHasUser(site.server.GetProtocol())) {
		needs_user = true;
		if (site.credentials.logonType_ == LogonType::interactive) {
			title = _("Enter username");
			header = _("Please enter a username for this server:");
			canRemember = false;
		}
		else {
			title = _("Enter username and password");
			header = _("Please enter username and password for this server:");
			needs_pass = true;
		}
	}
	else {
		needs_pass = true;
		title = _("Enter password");
		header = _("Please enter a password for this server:");
	}

	wxDialogEx pwdDlg;
	if (!pwdDlg.Create(wxGetApp().GetTopWindow(), nullID, title)) {
		return false;
	}
	auto& lay = pwdDlg.layout();
	auto* main = lay.createMain(&pwdDlg, 1);

	main->Add(new wxStaticText(&pwdDlg, nullID, header));

	auto* inner = lay.createFlex(2);
	main->Add(inner);

	std::wstring const& name = site.GetName();
	if (!name.empty()) {
		inner->Add(new wxStaticText(&pwdDlg, nullID, _("Name:")));
		inner->Add(new wxStaticText(&pwdDlg, nullID, LabelEscape(name)));
	}

	inner->Add(new wxStaticText(&pwdDlg, nullID, _("Host:")));
	inner->Add(new wxStaticText(&pwdDlg, nullID, LabelEscape(site.Format(ServerFormat::with_optional_port))));

	if (!site.server.GetUser().empty()) {
		inner->Add(new wxStaticText(&pwdDlg, nullID, _("User:")));
		inner->Add(new wxStaticText(&pwdDlg, nullID, LabelEscape(site.server.GetUser())));
	}

	main->AddSpacer(0);

	inner = lay.createFlex(2);
	main->Add(inner);

	wxTextCtrl* newUser{};
	if (needs_user) {
		inner->Add(new wxStaticText(&pwdDlg, nullID, _("&User:")), lay.valign);
		newUser = new wxTextCtrlEx(&pwdDlg, nullID, wxString());
		newUser->SetMinSize(wxSize(150, -1));
		newUser->SetFocus();
		inner->Add(newUser, lay.valign);
	}

	wxTextCtrl* password{};
	// STORJ encryption-key field removed - unreachable, --disable-storj
	if (needs_pass) {
		inner->Add(new wxStaticText(&pwdDlg, nullID, _("&Password:")), lay.valign);
		password = new wxTextCtrlEx(&pwdDlg, nullID, wxString(), wxDefaultPosition, wxDefaultSize, wxTE_PASSWORD);
		password->SetMinSize(wxSize(150, -1));
		if (!newUser) {
			password->SetFocus();
		}
		inner->Add(password, lay.valign);
	}

	wxCheckBox* remember{};
	if (canRemember && needs_pass) {
		main->AddSpacer(0);
		remember = new wxCheckBox(&pwdDlg, nullID, _("&Remember password until FZConnector is closed"));
		remember->SetValue(true);
		main->Add(remember);
	}

	auto* buttons = lay.createButtonSizer(&pwdDlg, main, true);

	auto ok = new wxButton(&pwdDlg, wxID_OK, _("&OK"));
	ok->SetDefault();
	buttons->AddButton(ok);

	auto cancel = new wxButton(&pwdDlg, wxID_CANCEL, _("Cancel"));
	buttons->AddButton(cancel);

	buttons->Realize();

	pwdDlg.GetSizer()->Fit(&pwdDlg);
	pwdDlg.GetSizer()->SetSizeHints(&pwdDlg);

	while (true) {
		if (pwdDlg.ShowModal() != wxID_OK) {
			return false;
		}

		if (newUser) {
			auto user = newUser->GetValue().ToStdWstring();
			if (user.empty()) {
				wxMessageBoxEx(_("No username given."), _("Invalid input"), wxICON_EXCLAMATION);
				continue;
			}
			site.server.SetUser(user);
		}

		if (password) {
			std::wstring pass = password->GetValue().ToStdWstring();
			// STORJ encryption-key concat removed - unreachable, --disable-storj
			site.credentials.SetPass(pass);
		}

		if (remember && remember->IsChecked()) {
			RememberPassword(site);
		}

		break;
	}

	return true;
}


std::optional<std::string> KeyfilePasswordManager::query_password(Site const& site, std::string const& file, std::string const& fingerprint, std::string const& comment, bool & remember)
{
	wxDialogEx pwdDlg;
	if (!pwdDlg.Create(wxGetApp().GetTopWindow(), nullID, _("Enter SSH keyfile password"))) {
		return {};
	}
	auto& lay = pwdDlg.layout();
	auto* main = lay.createMain(&pwdDlg, 1);

	wxString header;
	if (site) {
		header = _("Please enter the password of the SSH private key file to log into the server.");
	}
	else {
		header = _("Please enter the password of SSH private key file.");
	}

	main->Add(new wxStaticText(&pwdDlg, nullID, header));

	if (site) {
		auto heading = new wxStaticText(&pwdDlg, nullID, _("Server"));
		heading->SetFont(heading->GetFont().Bold());
		main->Add(heading);

		auto inner = lay.createFlex(2);
		main->Add(inner, 0, wxLEFT, lay.indent);

		std::wstring const& name = site.GetName();
		if (!name.empty()) {
			inner->Add(new wxStaticText(&pwdDlg, nullID, _("Name:")));
			inner->Add(new wxStaticText(&pwdDlg, nullID, LabelEscape(name)));
		}

		inner->Add(new wxStaticText(&pwdDlg, nullID, _("Host:")));
		inner->Add(new wxStaticText(&pwdDlg, nullID, LabelEscape(site.Format(ServerFormat::with_optional_port))));

		if (!site.server.GetUser().empty()) {
			inner->Add(new wxStaticText(&pwdDlg, nullID, _("User:")));
			inner->Add(new wxStaticText(&pwdDlg, nullID, LabelEscape(site.server.GetUser())));
		}
		main->AddSpacer(0);
	}


	if (!file.empty() || !fingerprint.empty() || !comment.empty()) {
		auto heading = new wxStaticText(&pwdDlg, nullID, _("Key details"));
		heading->SetFont(heading->GetFont().Bold());
		main->Add(heading);
		auto inner = lay.createFlex(2);
		main->Add(inner, 0, wxLEFT, lay.indent);

		if (!file.empty()) {
			inner->Add(new wxStaticText(&pwdDlg, nullID, _("Filename:")));
			inner->Add(new wxStaticText(&pwdDlg, nullID, LabelEscape(fz::to_wstring_from_utf8(file))));
		}
		if (!fingerprint.empty()) {
			inner->Add(new wxStaticText(&pwdDlg, nullID, _("Fingerprint:")));
			inner->Add(new wxStaticText(&pwdDlg, nullID, LabelEscape(fz::to_wstring_from_utf8(fingerprint))));
		}
		if (!comment.empty()) {
			inner->Add(new wxStaticText(&pwdDlg, nullID, _("Comment:")));
			inner->Add(new wxStaticText(&pwdDlg, nullID, LabelEscape(fz::to_wstring_from_utf8(comment))));
		}

		main->AddSpacer(0);
	}

	wxTextCtrlEx* password{};
	wxCheckBox* cbRemember{};

	{
		bool can_remember = !file.empty() || !fingerprint.empty();
		password = new wxTextCtrlEx(&pwdDlg, nullID, {}, wxDefaultPosition, wxDefaultSize, wxTE_PASSWORD);
		auto inner = lay.createFlex(2);
		main->Add(inner);
		inner->Add(new wxStaticText(&pwdDlg, nullID, _("&Password:")), lay.valign);
		password->SetMinSize(wxSize(150, -1));
		password->SetFocus();
		inner->Add(password, lay.valign);

		if (can_remember) {
			cbRemember = new wxCheckBox(&pwdDlg, nullID, _("&Remember password until FZConnector is closed"));
			cbRemember->SetValue(true);
			main->Add(cbRemember);
		}
	}

	auto* buttons = lay.createButtonSizer(&pwdDlg, main, true);

	auto ok = new wxButton(&pwdDlg, wxID_OK, _("&OK"));
	ok->SetDefault();
	buttons->AddButton(ok);

	auto cancel = new wxButton(&pwdDlg, wxID_CANCEL, _("Cancel"));
	buttons->AddButton(cancel);

	buttons->Realize();

	pwdDlg.GetSizer()->Fit(&pwdDlg);
	pwdDlg.GetSizer()->SetSizeHints(&pwdDlg);

	if (pwdDlg.ShowModal() != wxID_OK) {
		return {};
	}

	if (cbRemember && cbRemember->GetValue()) {
		remember = true;
	}

	return fz::to_utf8(password->GetValue());
}

