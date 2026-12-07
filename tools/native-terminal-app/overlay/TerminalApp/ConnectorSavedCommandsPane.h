// Copyright (c) The Connector contributors.
// Licensed under the MIT license.
#pragma once

#include "ConnectorSavedCommands.h"
#include "ConnectorSavedCommandsEditor.h"
#include <functional>
#include <memory>
#include <unordered_map>
#include <winrt/Windows.UI.Xaml.Controls.Primitives.h>
#include <winrt/Windows.UI.Xaml.Markup.h>
#include <winrt/Microsoft.UI.Xaml.Controls.h>

namespace winrt::TerminalApp::implementation
{
    namespace SavedCommands = ::Microsoft::Terminal::SavedCommands;
    namespace SavedXaml = winrt::Windows::UI::Xaml;
    namespace SavedControls = winrt::Windows::UI::Xaml::Controls;
    namespace SavedMux = winrt::Microsoft::UI::Xaml::Controls;
    // A window-owned view of the user command library. It never owns a shell or
    // remembers a terminal: the page resolves the active control on each paste.
    class ConnectorSavedCommandsPane : public std::enable_shared_from_this<ConnectorSavedCommandsPane>
    {
    public:
        using ShowDialog = std::function<winrt::Windows::Foundation::IAsyncOperation<SavedControls::ContentDialogResult>(SavedControls::ContentDialog)>;

        ConnectorSavedCommandsPane(std::filesystem::path path,
                                   std::function<bool(const winrt::hstring&)> paste,
                                   std::function<bool()> canPaste, ShowDialog showDialog) :
            _store{std::move(path)}, _paste{std::move(paste)},
            _canPaste{std::move(canPaste)}, _showDialog{std::move(showDialog)} {}

        SavedControls::Grid Root() const { return _root; }
        bool IsEditing() const { return _editing; }

        double WidthForWindow(double availableWidth) const
        {
            constexpr double terminalMinimum = 320;
            if (!_library.visible || availableWidth < terminalMinimum + SavedCommands::MinimumWidth + 1) return 36;
            return std::min(_library.width, availableWidth - terminalMinimum - 1);
        }

        void SetAvailableWidth(double width)
        {
            if (width <= 0) return;
            _availableWidth = width;
            ApplyLayout();
        }

        void Initialize()
        {
            const auto weak = weak_from_this();
            _root.Name(L"SavedCommandsPane");
            _root.MinWidth(36);
            SavedControls::ColumnDefinition gripColumn;
            gripColumn.Width({5, SavedXaml::GridUnitType::Pixel});
            _root.ColumnDefinitions().Append(gripColumn);
            _root.ColumnDefinitions().Append(SavedControls::ColumnDefinition{});

            auto grip = _resizeGrip;
            grip.Name(L"SavedCommandsResizeGrip");
            grip.HorizontalAlignment(SavedXaml::HorizontalAlignment::Stretch);
            grip.VerticalAlignment(SavedXaml::VerticalAlignment::Stretch);
            SavedControls::ToolTipService::SetToolTip(grip, winrt::box_value(L"Resize saved commands"));
            grip.DragStarted([weak](auto&&, auto&&) { if (auto self = weak.lock()) self->_resizing = true; });
            grip.DragDelta([weak](auto&&, const SavedControls::Primitives::DragDeltaEventArgs& e) {
                if (auto self = weak.lock(); self && self->_library.visible)
                {
                    const auto maximum = std::min(SavedCommands::MaximumWidth, self->_availableWidth - 321);
                    if (maximum >= SavedCommands::MinimumWidth)
                        self->_root.Width(std::clamp(self->_root.Width() - e.HorizontalChange(), SavedCommands::MinimumWidth, maximum));
                }
            });
            grip.DragCompleted([weak](auto&&, auto&&) {
                if (auto self = weak.lock())
                {
                    self->_resizing = false;
                    const auto width = self->_root.Width();
                    if (width >= SavedCommands::MinimumWidth)
                        self->Change([width](auto& library) { if (library.visible) library.width = width; });
                }
            });
            _root.Children().Append(grip);

            SavedControls::Grid::SetColumn(_body, 1);
            _body.Margin({8, 6, 6, 6});
            for (const auto unit : {SavedXaml::GridUnitType::Auto,
                                    SavedXaml::GridUnitType::Star, SavedXaml::GridUnitType::Auto})
            {
                SavedControls::RowDefinition row;
                row.Height({1, unit});
                _body.RowDefinitions().Append(row);
            }
            _root.Children().Append(_body);

            SavedControls::Grid header;
            header.Margin({0, 0, 0, 4});
            header.ColumnDefinitions().Append(SavedControls::ColumnDefinition{});
            for (int i = 0; i < 2; ++i)
            {
                SavedControls::ColumnDefinition column;
                column.Width({1, SavedXaml::GridUnitType::Auto});
                header.ColumnDefinitions().Append(column);
            }
            _title.Text(L"Saved commands");
            _title.FontSize(13);
            _title.FontWeight(winrt::Windows::UI::Text::FontWeights::SemiBold());
            _title.TextTrimming(SavedXaml::TextTrimming::CharacterEllipsis);
            _title.VerticalAlignment(SavedXaml::VerticalAlignment::Center);
            header.Children().Append(_title);
            _toggle.Content(Icon(L"\xE76C"));
            _toggle.Padding({6, 4, 6, 4});
            _toggle.MinWidth(28);
            _toggle.MinHeight(28);
            _toggle.Click([weak](auto&&, auto&&) {
                if (auto self = weak.lock()) self->Change([](auto& library) { library.visible = !library.visible; });
            });
            SavedControls::Grid::SetColumn(_toggle, 2);
            header.Children().Append(_toggle);
            _body.Children().Append(header);

            _toolbar.Orientation(SavedControls::Orientation::Horizontal);
            _toolbar.Margin({4, 0, 2, 0});
            const auto add = Button(L"Add command", L"\xE710");
            add.Click([weak](auto&&, auto&&) { if (auto self = weak.lock()) self->EditCommand({}); });
            _toolbar.Children().Append(add);
            const auto group = Button(L"New folder", L"\xE8F4");
            group.Margin({2, 0, 0, 0});
            group.Click([weak](auto&&, auto&&) { if (auto self = weak.lock()) self->EditGroup({}); });
            _toolbar.Children().Append(group);
            SavedControls::Grid::SetColumn(_toolbar, 1);
            header.Children().Append(_toolbar);

            _tree.Name(L"SavedCommandsTree");
            _tree.SelectionMode(SavedMux::TreeViewSelectionMode::Single);
            // Keep the native hover, selection and focus template, while giving
            // the star column a finite width so long labels really ellipsize.
            _tree.ItemContainerStyle(SavedXaml::Markup::XamlReader::Load(LR"(
                <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                       xmlns:mux="using:Microsoft.UI.Xaml.Controls" TargetType="mux:TreeViewItem">
                    <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
                </Style>)").as<SavedXaml::Style>());
            _tree.Resources().Insert(winrt::box_value(L"TreeViewItemMinHeight"), winrt::box_value(28.0));
            _tree.Resources().Insert(winrt::box_value(L"TreeViewItemContentHeight"), winrt::box_value(20.0));
            _tree.Resources().Insert(winrt::box_value(L"TreeViewItemPresenterMargin"), winrt::box_value(SavedXaml::Thickness{2, 0, 2, 0}));
            _tree.Resources().Insert(winrt::box_value(L"TreeViewItemPresenterPadding"), winrt::box_value(SavedXaml::Thickness{0, 2, 0, 2}));
            _commandPreviewStyle = SavedXaml::Markup::XamlReader::Load(LR"(
                <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="TextBlock">
                    <Setter Property="FontFamily" Value="Cascadia Mono"/>
                    <Setter Property="FontSize" Value="11"/>
                    <Setter Property="Foreground" Value="{ThemeResource TextFillColorSecondaryBrush}"/>
                </Style>)").as<SavedXaml::Style>();
            // The default template binds Content to TextBlock.Text, which prints
            // a UIElement's type name. Present the existing row controls instead.
            _tree.ItemTemplate(SavedXaml::Markup::XamlReader::Load(LR"(
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <Grid>
                        <ContentPresenter Content="{Binding Content}" HorizontalContentAlignment="Stretch" VerticalAlignment="Center"/>
                    </Grid>
                </DataTemplate>)").as<SavedXaml::DataTemplate>());
            _tree.CanDragItems(false);
            _tree.CanReorderItems(false);
            _tree.Background(SavedXaml::Media::SolidColorBrush{winrt::Windows::UI::Colors::Transparent()});
            _tree.ItemInvoked([weak](auto&&, auto&&) { if (auto self = weak.lock()) self->UpdateSelection(); });
            _tree.KeyUp([weak](auto&&, auto&&) { if (auto self = weak.lock()) self->UpdateSelection(); });
            _tree.Expanding([weak](auto&&, const SavedMux::TreeViewExpandingEventArgs& e) {
                if (auto self = weak.lock()) self->SetExpanded(e.Node(), true);
            });
            _tree.Collapsed([weak](auto&&, const SavedMux::TreeViewCollapsedEventArgs& e) {
                if (auto self = weak.lock()) self->SetExpanded(e.Node(), false);
            });
            _tree.Loaded([weak](auto&&, auto&&) { if (auto self = weak.lock()) self->ObserveContainers(); });
            _tree.Unloaded([weak](auto&&, auto&&) { if (auto self = weak.lock()) self->_containerContentChanging.revoke(); });
            SavedControls::Grid::SetRow(_tree, 1);
            _body.Children().Append(_tree);

            _status.FontSize(12);
            _status.TextWrapping(SavedXaml::TextWrapping::Wrap);
            _status.Visibility(SavedXaml::Visibility::Collapsed);
            SavedControls::Grid::SetRow(_status, 2);
            _body.Children().Append(_status);

            _timer.Interval(std::chrono::seconds{1});
            _timer.Tick([weak](auto&&, auto&&) {
                if (auto self = weak.lock(); self && !self->_resizing && !self->_editing) self->Reload();
            });
            _root.Loaded([weak](auto&&, auto&&) { if (auto self = weak.lock()) { self->Reload(); self->_timer.Start(); } });
            _root.Unloaded([weak](auto&&, auto&&) { if (auto self = weak.lock()) self->_timer.Stop(); });
            Reload(true);
        }

        void RefreshState()
        {
            if (!_error) _status.Text(L"");
            _status.Visibility(_error && WidthForWindow(_availableWidth) > 36 ? SavedXaml::Visibility::Visible : SavedXaml::Visibility::Collapsed);
        }

    private:
        SavedCommands::Store _store;
        SavedCommands::Library _library;
        std::function<bool(const winrt::hstring&)> _paste;
        std::function<bool()> _canPaste;
        ShowDialog _showDialog;
        SavedControls::Grid _root, _body;
        SavedControls::TextBlock _title, _status;
        SavedControls::Button _toggle;
        SavedControls::Primitives::Thumb _resizeGrip;
        SavedControls::StackPanel _toolbar;
        SavedMux::TreeView _tree;
        SavedControls::ListViewBase::ContainerContentChanging_revoker _containerContentChanging;
        SavedXaml::Style _commandPreviewStyle{nullptr};
        SavedXaml::DispatcherTimer _timer;
        std::unordered_map<std::string, SavedMux::TreeViewNode> _nodes;
        bool _building = false, _resizing = false, _editing = false, _loadFailed = false, _error = false;
        double _availableWidth = 1000;

        static SavedControls::FontIcon Icon(const wchar_t* glyph)
        {
            SavedControls::FontIcon icon;
            icon.Glyph(glyph);
            icon.FontSize(14);
            return icon;
        }

        static SavedControls::Button Button(const wchar_t* label, const wchar_t* glyph)
        {
            SavedControls::Button button;
            button.Content(Icon(glyph));
            button.Padding({6, 4, 6, 4});
            button.MinWidth(28);
            button.MinHeight(28);
            SavedControls::ToolTipService::SetToolTip(button, winrt::box_value(label));
            SavedXaml::Automation::AutomationProperties::SetName(button, label);
            return button;
        }

        static std::string NewId()
        {
            GUID id{};
            winrt::check_hresult(CoCreateGuid(&id));
            return winrt::to_string(winrt::to_hstring(winrt::guid{id}));
        }

        std::string SelectedId() const
        {
            const auto selected = _tree.SelectedNode();
            for (const auto& [id, node] : _nodes) if (node == selected) return id;
            return {};
        }

        SavedCommands::Group* FindGroup(const std::string& id)
        {
            for (auto& group : _library.groups) if (group.id == id) return &group;
            return nullptr;
        }

        SavedCommands::Command* FindCommand(const std::string& id)
        {
            for (auto& command : _library.ungrouped) if (command.id == id) return &command;
            for (auto& group : _library.groups)
                for (auto& command : group.commands) if (command.id == id) return &command;
            return nullptr;
        }

        void Error(const std::exception& e)
        {
            _error = true;
            _status.Text(winrt::to_hstring(e.what()));
            RefreshState();
        }

        static bool SameCommands(const std::vector<SavedCommands::Command>& left, const std::vector<SavedCommands::Command>& right)
        {
            return left.size() == right.size() && std::equal(left.begin(), left.end(), right.begin(), [](const auto& a, const auto& b) {
                return a.id == b.id && a.name == b.name && a.text == b.text;
            });
        }

        static bool SameTree(const SavedCommands::Library& left, const SavedCommands::Library& right)
        {
            return SameCommands(left.ungrouped, right.ungrouped) && left.groups.size() == right.groups.size() &&
                std::equal(left.groups.begin(), left.groups.end(), right.groups.begin(), [](const auto& a, const auto& b) {
                    return a.id == b.id && a.name == b.name && a.expanded == b.expanded && SameCommands(a.commands, b.commands);
                });
        }

        void ApplyLibrary(SavedCommands::Library latest, bool force = false)
        {
            const bool rebuild = force || !SameTree(_library, latest);
            _library = std::move(latest);
            _loadFailed = false;
            _error = false;
            if (rebuild)
            {
                Rebuild();
            }
            else
            {
                // Visibility, width and revision changes retain the realized
                // nodes and their selection, including updates from a peer.
                ApplyLayout();
                UpdateSelection();
            }
        }

        void Reload(bool force = false)
        {
            try
            {
                auto latest = _store.Load();
                if (force || _loadFailed || latest.revision != _library.revision)
                {
                    ApplyLibrary(std::move(latest), force);
                }
                RefreshState();
            }
            catch (const std::exception& e) { _loadFailed = true; Error(e); }
        }

        template<typename F> bool Change(F change)
        {
            try
            {
                auto latest = _store.Load();
                change(latest);
                _store.Save(latest);
                ApplyLibrary(std::move(latest));
                return true;
            }
            catch (const std::exception& e) { Error(e); return false; }
        }

        void SetExpanded(const SavedMux::TreeViewNode& node, bool expanded)
        {
            if (_building) return;
            for (const auto& [id, item] : _nodes)
            {
                if (item == node && FindGroup(id))
                {
                    // Do not reconstruct the tree during its own expand event.
                    try
                    {
                        auto latest = _store.Load();
                        for (auto& group : latest.groups) if (group.id == id) group.expanded = expanded;
                        _store.Save(latest);
                        // Keep the old revision until the next refresh so peer
                        // edits read here are also reflected in the tree.
                        if (auto group = FindGroup(id)) group->expanded = expanded;
                    }
                    catch (const std::exception& e) { Error(e); }
                    return;
                }
            }
        }

        void Paste(const std::string& id)
        {
            // Resolve the entry and selected terminal at activation time, never
            // retain a channel in an item handler and never append a newline.
            if (_loadFailed) return;
            if (const auto command = FindCommand(id); command && SavedCommands::IsPasteable(command->text) && _canPaste())
            {
                _paste(winrt::to_hstring(command->text));
            }
            RefreshState();
        }

        void ObserveContainers()
        {
            _containerContentChanging.revoke();
            // WinUI 2 exposes recycling on the ListViewBase in its TreeView
            // template, not on TreeView itself. Rebind after a template reload.
            if (const auto list = _tree.as<SavedControls::IControlProtected>().GetTemplateChild(L"ListControl").try_as<SavedControls::ListViewBase>())
            {
                _containerContentChanging = list.ContainerContentChanging(winrt::auto_revoke,
                    [](auto&&, const SavedControls::ContainerContentChangingEventArgs& e) {
                        if (const auto container = e.ItemContainer(); e.InRecycleQueue() && container)
                        {
                            container.ContextFlyout(nullptr);
                            if (const auto chevron = container.as<SavedControls::IControlProtected>().GetTemplateChild(L"ExpandCollapseChevron").try_as<SavedControls::Grid>())
                                chevron.Visibility(SavedXaml::Visibility::Visible);
                        }
                    });
            }
        }

        void PrepareRow(const std::string& id, const SavedControls::Grid& row, bool rootCommand)
        {
            const auto found = _nodes.find(id);
            if (found == _nodes.end() || found->second.Content() != row) return;
            if (const auto container = _tree.ContainerFromNode(found->second).try_as<SavedMux::TreeViewItem>())
            {
                // Put the same menu on the focusable native container so the
                // menu key and Shift+F10 work as well as pointer context menus.
                container.ContextFlyout(row.ContextFlyout());
                if (const auto chevron = container.as<SavedControls::IControlProtected>().GetTemplateChild(L"ExpandCollapseChevron").try_as<SavedControls::Grid>())
                {
                    // The native template reserves a chevron even for leaves.
                    // Root commands use that slot; children retain the native
                    // indentation. Read its inset instead of offsetting rows.
                    row.Padding(rootCommand ? SavedXaml::Thickness{chevron.Padding().Left, 0, 0, 0} : SavedXaml::Thickness{});
                    chevron.Visibility(rootCommand ? SavedXaml::Visibility::Collapsed : SavedXaml::Visibility::Visible);
                }
            }
        }

        void Select(const std::string& id)
        {
            if (const auto found = _nodes.find(id); found != _nodes.end()) _tree.SelectedNode(found->second);
            UpdateSelection();
        }

        SavedMux::TreeViewNode Node(const std::string& id, const std::string& name, bool group, bool rootCommand = false)
        {
            const auto weak = weak_from_this();
            SavedMux::TreeViewNode node;
            SavedControls::Grid row;
            row.Name(group ? L"SavedCommandFolderRow" : L"SavedCommandRow");
            row.MinHeight(group ? 24 : 34);
            row.HorizontalAlignment(SavedXaml::HorizontalAlignment::Stretch);
            row.Background(SavedXaml::Media::SolidColorBrush{winrt::Windows::UI::Colors::Transparent()});
            SavedControls::ColumnDefinition iconColumn;
            iconColumn.Width({1, SavedXaml::GridUnitType::Auto});
            row.ColumnDefinitions().Append(iconColumn);
            row.ColumnDefinitions().Append(SavedControls::ColumnDefinition{});
            const auto icon = Icon(group ? L"\xE8B7" : L"\xE756");
            icon.Name(group ? L"SavedCommandFolderIcon" : rootCommand ? L"SavedRootCommandIcon" : L"SavedCommandIcon");
            icon.FontSize(12);
            icon.Width(12);
            icon.Margin({0, 0, 6, 0});
            icon.VerticalAlignment(SavedXaml::VerticalAlignment::Center);
            row.Children().Append(icon);
            SavedControls::StackPanel text;
            text.VerticalAlignment(SavedXaml::VerticalAlignment::Center);
            SavedControls::Grid::SetColumn(text, 1);
            SavedControls::TextBlock label;
            label.Text(winrt::to_hstring(name));
            label.FontSize(13);
            if (group) label.FontWeight(winrt::Windows::UI::Text::FontWeights::SemiBold());
            label.TextWrapping(SavedXaml::TextWrapping::NoWrap);
            label.MaxLines(1);
            label.TextTrimming(SavedXaml::TextTrimming::CharacterEllipsis);
            text.Children().Append(label);
            if (!group)
            {
                if (const auto command = FindCommand(id))
                {
                    SavedControls::TextBlock preview;
                    preview.Style(_commandPreviewStyle);
                    preview.MaxLines(1);
                    preview.TextWrapping(SavedXaml::TextWrapping::NoWrap);
                    preview.TextTrimming(SavedXaml::TextTrimming::CharacterEllipsis);
                    preview.Name(L"SavedCommandPreview");
                    preview.Text(winrt::to_hstring(command->text));
                    text.Children().Append(preview);
                    SavedXaml::Automation::AutomationProperties::SetName(row, winrt::to_hstring(name + ", " + command->text));
                }
            }
            row.Children().Append(text);
            node.Content(row);
            _nodes[id] = node;
            row.Loaded([weak, id, rootCommand](const winrt::Windows::Foundation::IInspectable& sender, auto&&) {
                if (auto self = weak.lock()) self->PrepareRow(id, sender.as<SavedControls::Grid>(), rootCommand);
            });
            if (!group)
            {
                row.DoubleTapped([weak, id](auto&&, const SavedXaml::Input::DoubleTappedRoutedEventArgs& e) {
                    e.Handled(true);
                    if (auto self = weak.lock()) { self->Select(id); self->Paste(id); }
                });
                if (const auto command = FindCommand(id))
                    SavedControls::ToolTipService::SetToolTip(row, winrt::box_value(winrt::to_hstring(command->text)));
            }
            if (!id.empty())
            {
                SavedControls::MenuFlyout menu;
                auto item = [&](const wchar_t* text, auto callback) {
                    SavedControls::MenuFlyoutItem entry;
                    entry.Text(text);
                    entry.Click([weak, id, callback](auto&&, auto&&) { if (auto self = weak.lock()) callback(self, id); });
                    menu.Items().Append(entry);
                };
                if (group)
                    item(L"Rename folder", [](auto self, const auto& key) { self->EditGroup(key); });
                else
                {
                    item(L"Paste", [](auto self, const auto& key) { self->Paste(key); });
                    item(L"Edit", [](auto self, const auto& key) { self->EditCommand(key); });
                }
                item(L"Move up", [](auto self, const auto& key) { self->Move(key, -1); });
                item(L"Move down", [](auto self, const auto& key) { self->Move(key, 1); });
                item(group ? L"Delete folder" : L"Delete command", [](auto self, const auto& key) { self->Delete(key); });
                menu.Opening([weak, id](const winrt::Windows::Foundation::IInspectable& sender, auto&&) {
                    if (auto self = weak.lock())
                    {
                        self->Select(id);
                        const auto command = self->FindCommand(id);
                        const bool exists = command || self->FindGroup(id);
                        for (const auto entry : sender.as<SavedControls::MenuFlyout>().Items())
                        {
                            if (const auto action = entry.try_as<SavedControls::MenuFlyoutItem>())
                                action.IsEnabled(exists && (action.Text() != L"Paste" ||
                                    (!self->_loadFailed && command && SavedCommands::IsPasteable(command->text) && self->_canPaste())));
                        }
                    }
                });
                row.ContextFlyout(menu);
            }
            return node;
        }

        void Rebuild()
        {
            const auto selected = SelectedId();
            _building = true;
            const auto reset = wil::scope_exit([&] { _building = false; });
            // WinUI clears a selected node before unsubscribing its children
            // handler. Keep our strong node references until both selection
            // and roots are detached, so that unsubscribe cannot use a freed
            // node after a hidden refresh, edit or deletion.
            _tree.SelectedNode(nullptr);
            _tree.RootNodes().Clear();
            _nodes.clear();
            for (const auto& group : _library.groups)
            {
                const auto node = Node(group.id, group.name, true);
                for (const auto& command : group.commands) node.Children().Append(Node(command.id, command.name, false));
                node.IsExpanded(group.expanded);
                _tree.RootNodes().Append(node);
            }
            for (const auto& command : _library.ungrouped)
                _tree.RootNodes().Append(Node(command.id, command.name, false, true));
            if (const auto found = _nodes.find(selected); found != _nodes.end()) _tree.SelectedNode(found->second);
            ApplyLayout();
            UpdateSelection();
        }

        void ApplyLayout()
        {
            const auto width = WidthForWindow(_availableWidth);
            const bool expanded = _library.visible && width > 36;
            const bool canExpand = _availableWidth >= 321 + SavedCommands::MinimumWidth;
            const auto visibility = expanded ? SavedXaml::Visibility::Visible : SavedXaml::Visibility::Collapsed;
            _resizeGrip.IsEnabled(expanded);
            _root.Width(width);
            _body.Margin(expanded ? SavedXaml::Thickness{8, 6, 6, 6} : SavedXaml::Thickness{0, 6, 0, 0});
            _title.Visibility(visibility);
            _toolbar.Visibility(visibility);
            _tree.Visibility(visibility);
            _status.Visibility(expanded && _error ? SavedXaml::Visibility::Visible : SavedXaml::Visibility::Collapsed);
            _toggle.Content(Icon(expanded ? L"\xE76C" : L"\xE76B"));
            _toggle.IsEnabled(canExpand);
            const auto label = !canExpand ? L"Widen the window to show saved commands" : expanded ? L"Hide saved commands" : L"Show saved commands";
            SavedControls::ToolTipService::SetToolTip(_toggle, winrt::box_value(label));
            SavedXaml::Automation::AutomationProperties::SetName(_toggle, label);
        }

        void UpdateSelection()
        {
            RefreshState();
        }

        void Move(const std::string& id, int direction)
        {
            Change([&](auto& library) {
                auto move = [&](auto& items) {
                    for (size_t i = 0; i < items.size(); ++i)
                        if (items[i].id == id)
                        {
                            if (direction < 0 && i > 0) std::swap(items[i], items[i - 1]);
                            if (direction > 0 && i + 1 < items.size()) std::swap(items[i], items[i + 1]);
                            return true;
                        }
                    return false;
                };
                if (move(library.groups) || move(library.ungrouped)) return;
                for (auto& group : library.groups) if (move(group.commands)) return;
            });
        }

        safe_void_coroutine EditGroup(std::string id)
        {
            const auto lifetime = shared_from_this();
            if (_editing) co_return;
            _editing = true;
            const auto reset = wil::scope_exit([&] { _editing = false; });
            Reload();
            const auto existing = FindGroup(id);
            if (!id.empty() && !existing) co_return;
            const auto originalName = existing ? existing->name : std::string{};
            SavedControls::TextBox name;
            name.Header(winrt::box_value(L"Folder name"));
            name.Text(existing ? winrt::to_hstring(existing->name) : L"");
            name.MaxLength(200);
            SavedControls::StackPanel form;
            form.Children().Append(name);
            SavedControls::TextBlock validation;
            validation.TextWrapping(SavedXaml::TextWrapping::Wrap);
            validation.Margin({0, 12, 0, 0});
            form.Children().Append(validation);
            const auto title = winrt::hstring{existing ? L"Rename folder" : L"New folder"};
            while (co_await ShowSavedCommandsEditor(EditorHost(), title, form) == SavedControls::ContentDialogResult::Primary)
            {
                const auto value = winrt::to_string(name.Text());
                if (Change([&](auto& library) {
                    if (id.empty()) library.groups.push_back({NewId(), value, true, {}});
                    else SavedCommands::RenameGroup(library, id, originalName, value);
                })) co_return;
                validation.Text(_status.Text());
            }
        }

        safe_void_coroutine EditCommand(std::string id)
        {
            const auto lifetime = shared_from_this();
            if (_editing) co_return;
            _editing = true;
            const auto reset = wil::scope_exit([&] { _editing = false; });
            Reload();
            const auto existing = FindCommand(id);
            if (!id.empty() && !existing) co_return;
            const auto originalName = existing ? existing->name : std::string{};
            const auto originalText = existing ? existing->text : std::string{};
            std::string originalGroup;
            SavedControls::StackPanel form;
            SavedControls::TextBox name, text;
            name.Header(winrt::box_value(L"Name"));
            name.MaxLength(200);
            name.Text(existing ? winrt::to_hstring(existing->name) : L"");
            text.Header(winrt::box_value(L"Command"));
            text.Margin({0, 12, 0, 0});
            text.AcceptsReturn(false);
            text.MaxLength(16384);
            text.FontFamily(SavedXaml::Media::FontFamily{L"Cascadia Mono"});
            text.Text(existing ? winrt::to_hstring(existing->text) : L"");
            SavedControls::ComboBox group;
            group.Header(winrt::box_value(L"Folder"));
            group.Margin({0, 12, 0, 0});
            group.HorizontalAlignment(SavedXaml::HorizontalAlignment::Stretch);
            std::vector<std::string> groupIds{{}};
            group.Items().Append(winrt::box_value(L"None"));
            int selected = 0;
            for (const auto& entry : _library.groups)
            {
                groupIds.push_back(entry.id);
                group.Items().Append(winrt::box_value(winrt::to_hstring(entry.name)));
                if (entry.id == SelectedId() || std::any_of(entry.commands.begin(), entry.commands.end(), [&](const auto& command) { return command.id == id; }))
                    selected = static_cast<int>(groupIds.size()) - 1;
                if (std::any_of(entry.commands.begin(), entry.commands.end(), [&](const auto& command) { return command.id == id; })) originalGroup = entry.id;
            }
            group.SelectedIndex(selected);
            form.Children().Append(name);
            form.Children().Append(text);
            form.Children().Append(group);
            SavedControls::TextBlock validation;
            validation.TextWrapping(SavedXaml::TextWrapping::Wrap);
            validation.Margin({0, 12, 0, 0});
            form.Children().Append(validation);
            const auto title = winrt::hstring{existing ? L"Edit saved command" : L"Add command"};
            while (co_await ShowSavedCommandsEditor(EditorHost(), title, form) == SavedControls::ContentDialogResult::Primary)
            {
                const auto value = winrt::to_string(text.Text());
                if (!SavedCommands::IsPasteable(value))
                {
                    validation.Text(L"Enter a single-line command without tabs or control characters.");
                    continue;
                }
                const auto target = groupIds.at(static_cast<size_t>(group.SelectedIndex()));
                const auto savedId = id.empty() ? NewId() : id;
                const SavedCommands::Command command{savedId, winrt::to_string(name.Text()), value};
                if (Change([&](auto& library) {
                    if (!id.empty())
                    {
                        SavedCommands::EditCommand(library, {id, originalName, originalText}, originalGroup, command, target);
                        return;
                    }
                    auto* destination = &library.ungrouped;
                    if (!target.empty())
                    {
                        auto folder = std::find_if(library.groups.begin(), library.groups.end(), [&](const auto& item) { return item.id == target; });
                        if (folder == library.groups.end()) throw std::runtime_error("The selected group was removed in another window.");
                        destination = &folder->commands;
                    }
                    destination->push_back(command);
                })) co_return;
                validation.Text(_status.Text());
            }
        }

        SavedControls::Grid EditorHost() const
        {
            auto host = _root;
            for (SavedXaml::DependencyObject element = _root; element; element = SavedXaml::Media::VisualTreeHelper::GetParent(element))
                if (const auto grid = element.try_as<SavedControls::Grid>()) host = grid;
            return host;
        }

        safe_void_coroutine Delete(std::string id)
        {
            const auto lifetime = shared_from_this();
            if (_editing) co_return;
            _editing = true;
            const auto reset = wil::scope_exit([&] { _editing = false; });
            const auto selectedGroup = FindGroup(id);
            const auto selectedCommand = FindCommand(id);
            if (!selectedGroup && !selectedCommand) co_return;
            const bool group = selectedGroup != nullptr;
            SavedControls::ContentDialog dialog;
            dialog.Title(winrt::box_value(group ? L"Delete folder?" : L"Delete saved command?"));
            dialog.Content(winrt::box_value(winrt::to_hstring(group ? selectedGroup->name : selectedCommand->name)));
            dialog.PrimaryButtonText(L"Delete");
            dialog.CloseButtonText(L"Cancel");
            if (co_await _showDialog(dialog) != SavedControls::ContentDialogResult::Primary) co_return;
            Change([&](auto& library) {
                if (group)
                {
                    for (auto it = library.groups.begin(); it != library.groups.end(); ++it)
                        if (it->id == id)
                        {
                            library.ungrouped.insert(library.ungrouped.end(), it->commands.begin(), it->commands.end());
                            library.groups.erase(it);
                            return;
                        }
                }
                else
                {
                    auto erase = [&](auto& commands) { commands.erase(std::remove_if(commands.begin(), commands.end(), [&](const auto& command) { return command.id == id; }), commands.end()); };
                    erase(library.ungrouped);
                    for (auto& folder : library.groups) erase(folder.commands);
                }
            });
        }
    };
}
