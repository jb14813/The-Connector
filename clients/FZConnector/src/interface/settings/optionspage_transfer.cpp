#include "../fzconnector.h"
#include "../Options.h"
#include "../../include/sizeformatting.h"
#include "settingsdialog.h"
#include "optionspage.h"
#include "optionspage_transfer.h"
#include "../textctrlex.h"

#include <wx/statbox.h>

struct COptionsPageTransfer::impl final
{
	wxChoice* download_{};
	wxChoice* upload_{};
	wxTextCtrlEx* replace_{};
};

COptionsPageTransfer::COptionsPageTransfer()
	: impl_(std::make_unique<impl>())
{
}

COptionsPageTransfer::~COptionsPageTransfer()
{
}

bool COptionsPageTransfer::CreateControls(wxWindow* parent)
{
	auto const& lay = m_pOwner->layout();

	Create(parent);
	auto main = lay.createFlex(1);
	main->AddGrowableCol(0);
	SetSizer(main);

	main->Add(new wxStaticText(this, nullID, _("Select default action to perform if target file of a transfer already exists.")));

	{
		auto [box, inner] = lay.createStatBox(main, _("Default file exists action"), 2);
		inner->Add(new wxStaticText(box, nullID, _("&Downloads:")), lay.valign);
		impl_->download_ = new wxChoice(box, nullID);
		inner->Add(impl_->download_, lay.valign);
		inner->Add(new wxStaticText(box, nullID, _("&Uploads:")), lay.valign);
		impl_->upload_ = new wxChoice(box, nullID);
		inner->Add(impl_->upload_, lay.valign);

		auto actions = [](wxChoice* c) {
			c->AppendString(_("Ask for action"));
			c->AppendString(_("Overwrite file"));
			c->AppendString(_("Overwrite file if source file newer"));
			c->AppendString(_("Overwrite file if size differs"));
			c->AppendString(_("Overwrite file if size differs or source file is newer"));
			c->AppendString(_("Resume file transfer"));
			c->AppendString(_("Rename file"));
			c->AppendString(_("Skip file"));
		};
		actions(impl_->download_);
		actions(impl_->upload_);
	}

	main->Add(new wxStaticText(this, nullID, _("If using 'overwrite if newer', your system time has to be synchronized with the server. If the time differs (e.g. different timezone), specify a time offset in the site manager.")));

	{
		auto [box, inner] = lay.createStatBox(main, _("Filter invalid characters in filenames"), 1);
		inner->Add(new wxStaticText(box, nullID, _("Characters that are not supported by the local operating system in filenames are replaced if downloading such a file.")));
		auto innermost = lay.createFlex(2);
		inner->Add(innermost);
		innermost->Add(new wxStaticText(box, nullID, _("&Replace invalid characters with:")), lay.valign);
		impl_->replace_ = new wxTextCtrlEx(box, nullID, wxString(), wxDefaultPosition, wxSize(lay.dlgUnits(10), -1));
		impl_->replace_->SetMaxLength(1);
		innermost->Add(impl_->replace_, lay.valign);
#ifdef __WXMSW__
		wxString invalid = _T("\\ / : * ? \" < > |");
		wxString filtered = wxString::Format(_("The following characters will be replaced: %s"), invalid);
#else
		wxString invalid = _T("/");
		wxString filtered = wxString::Format(_("The following character will be replaced: %s"), invalid);
#endif
		inner->Add(new wxStaticText(box, nullID, filtered));
	}

	GetSizer()->Fit(this);

	return true;
}

bool COptionsPageTransfer::LoadPage()
{
	impl_->download_->SetSelection(m_pOptions->get_int(OPTION_FILEEXISTS_DOWNLOAD));
	impl_->upload_->SetSelection(m_pOptions->get_int(OPTION_FILEEXISTS_UPLOAD));
	impl_->replace_->ChangeValue(m_pOptions->get_string(OPTION_INVALID_CHAR_REPLACE));
	return true;
}

bool COptionsPageTransfer::SavePage()
{
	m_pOptions->set(OPTION_FILEEXISTS_DOWNLOAD, impl_->download_->GetSelection());
	m_pOptions->set(OPTION_FILEEXISTS_UPLOAD, impl_->upload_->GetSelection());
	m_pOptions->set(OPTION_INVALID_CHAR_REPLACE, impl_->replace_->GetValue().ToStdWstring());
	return true;
}

bool COptionsPageTransfer::Validate()
{
	std::wstring replace = impl_->replace_->GetValue().ToStdWstring();
#ifdef __WXMSW__
	if (replace == _T("\\") ||
		replace == _T("/") ||
		replace == _T(":") ||
		replace == _T("*") ||
		replace == _T("?") ||
		replace == _T("\"") ||
		replace == _T("<") ||
		replace == _T(">") ||
		replace == _T("|"))
#else
	if (replace == _T("/"))
#endif
	{
		return DisplayError(impl_->replace_, _("You cannot replace an invalid character with another invalid character. Please enter a character that is allowed in filenames."));
	}

	return true;
}
