#ifndef FILEZILLA_INTERFACE_BOOKMARKS_STORE_HEADER
#define FILEZILLA_INTERFACE_BOOKMARKS_STORE_HEADER

#include <string>
#include <vector>

class COptions;

struct Bookmark
{
	std::wstring name;
	std::wstring path;
};

// Simple flat list of (name, path) shortcuts persisted to settings.xml.
// Two instances live for the lifetime of the app — one for the local
// pane, one for the remote pane — owned by CMainFrame. The UI layer
// (CBookmarkPanel, context menu handlers) calls Add/Remove/Rename/
// MoveUp/MoveDown, which mutate the vector and immediately Save().
class CBookmarksStore final
{
public:
	enum class Kind { Local, Remote };

	CBookmarksStore(Kind kind, COptions& options);

	std::vector<Bookmark> const& List() const { return bookmarks_; }
	size_t Count() const { return bookmarks_.size(); }
	Kind GetKind() const { return kind_; }

	// Returns index of the inserted entry, or npos if the bookmark was
	// rejected (duplicate path, capacity exceeded, empty name/path).
	size_t Add(std::wstring name, std::wstring path);

	void Remove(size_t idx);
	void Rename(size_t idx, std::wstring name);

	// Reorder helpers. Return the new index of the moved item, or the
	// original index if the move would've gone out of range.
	size_t MoveUp(size_t idx);
	size_t MoveDown(size_t idx);

	bool HasPath(std::wstring const& path) const;

	static constexpr size_t npos = static_cast<size_t>(-1);
	static constexpr size_t kMaxBookmarks = 100;

private:
	void Load();
	void Save();

	Kind const kind_;
	COptions& options_;
	std::vector<Bookmark> bookmarks_;
};

#endif
