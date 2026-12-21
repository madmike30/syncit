using SyncIt.Core.Models;

namespace SyncIt.App.Forms;

internal enum ReviewAction { Hold, Keep, Restore, Trash }

internal sealed class DeletionWarningForm : Form
{
    private readonly ListView _files = new() { Dock = DockStyle.Fill, View = View.Details,
        CheckBoxes = true, FullRowSelect = true, HideSelection = false };
    internal ReviewAction Decision { get; private set; }
    private readonly HashSet<DeletionRecord> _selected = new();
    internal DeletionRecord[] Selection => _selected.ToArray();

    internal DeletionWarningForm(string account, IReadOnlyList<DeletionRecord> records, bool recoveryOnly)
    {
        Text = recoveryOnly ? "SyncIt — Recovery only • Check the empty folder and restart after recovery" : "SyncIt — Safety review";
        ClientSize = new Size(800, 540);
        MinimumSize = new Size(760, 500);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);
        Padding = new Padding(20);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var height in new[] { 44, 54, 0, 40, 50 })
            layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, height));
        Controls.Add(layout);
        layout.Controls.Add(new Label { Text = $"Sync paused • {records.Count:N0} deletions on hold", UseMnemonic = false,
            Font = new Font("Segoe UI", 16, FontStyle.Bold), Dock = DockStyle.Fill });
        layout.Controls.Add(new Label { Text = $"{account}\nReview individual files. Unselected items remain on hold. Keeping files excludes those paths from sync.",
            UseMnemonic = false, AutoEllipsis = true, Dock = DockStyle.Fill });
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var summary = new TabPage("Folder summary");
        var details = new TabPage("File details");
        tabs.TabPages.AddRange([summary, details]);
        layout.Controls.Add(tabs);
        var groups = new ListView { View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true };
        groups.Columns.Add("Folder • double-click to inspect", 440);
        groups.Columns.Add("Items", 90);
        groups.Columns.Add("Target", 145);
        summary.Controls.Add(groups);
        details.Controls.Add(_files);
        _files.Columns.Add("Relative path", 440);
        _files.Columns.Add("Target", 130);
        _files.Columns.Add("Bytes", 115);
        _files.BeginUpdate();
        foreach (var group in records.GroupBy(r => (Folder: Path.GetDirectoryName(r.RelativePath), r.Side)))
        {
            var target = group.Key.Side == SyncSide.Remote ? "Drive trash" : "Local trash";
            groups.Items.Add(new ListViewItem(new[] { string.IsNullOrEmpty(group.Key.Folder) ? "(root)" : group.Key.Folder,
                group.Count().ToString("N0"), target }) { Tag = _files.Items.Count });
            foreach (var r in group)
                _files.Items.Add(new ListViewItem(new[] {
                    r.TriggerReason == "RemovedFromDriveView" ? $"[Drive unavailable] {r.RelativePath}" : r.RelativePath,
                    target, r.SizeBytes.ToString("N0") }) { Tag = r });
        }
        _files.EndUpdate();
        groups.ItemActivate += (_, _) =>
        {
            if (groups.SelectedItems.Count == 0) return;
            tabs.SelectedIndex = 1;
            _files.EnsureVisible((int)groups.SelectedItems[0].Tag!);
            _files.TopItem = _files.Items[(int)groups.SelectedItems[0].Tag!];
        };
        var select = new CheckBox { Text = "Select all for review", AutoSize = true, Enabled = false };
        layout.Controls.Add(select);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        layout.Controls.Add(buttons);
        Button Add(string text, ReviewAction action)
        {
            var button = new Button { Text = text, AutoSize = true, Padding = new Padding(6, 3, 6, 3) };
            button.Click += (_, _) =>
            {
                if (action == ReviewAction.Keep)
                {
                    var folders = _selected.Where(r => r.TriggerReason == "FolderDeletedLocally")
                        .Select(r => r.RelativePath.TrimEnd('/') + "/").ToArray();
                    if (folders.Length > 0 && records.Any(r => !_selected.Contains(r) &&
                        folders.Any(f => r.RelativePath.StartsWith(f, StringComparison.OrdinalIgnoreCase))))
                    {
                        MessageBox.Show(this, "Review the held files inside this folder before excluding it.", "SyncIt");
                        return;
                    }
                }
                if (action == ReviewAction.Trash && MessageBox.Show(this,
                    $"Move exactly {Selection.Length:N0} selected items to trash? Review the target column first.",
                    "Confirm deletion", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
                Decision = action;
                Close();
            };
            buttons.Controls.Add(button);
            return button;
        }
        var hold = Add("Stay paused", ReviewAction.Hold);
        AcceptButton = CancelButton = hold;
        var keep = Add("Keep && exclude", ReviewAction.Keep);
        var restore = Add("Restore to PC", ReviewAction.Restore);
        var trash = Add("Review deletion", ReviewAction.Trash);
        void RefreshActions()
        {
            var selected = _selected;
            select.Enabled = tabs.SelectedIndex == 1;
            keep.Enabled = select.Enabled && selected.Count > 0;
            trash.Enabled = keep.Enabled && !recoveryOnly && selected.All(r => r.TriggerReason != "FolderDeletedLocally");
            restore.Enabled = keep.Enabled && selected.All(r => r.Side == SyncSide.Remote && r.TriggerReason != "FolderDeletedLocally");
            trash.Text = $"Review deletion ({selected.Count:N0})";
        }
        bool bulk = false;
        _files.ItemChecked += (_, e) =>
        {
            if (e.Item.Tag is not DeletionRecord item) return;
            var changed = e.Item.Checked ? _selected.Add(item) : _selected.Remove(item);
            if (changed && !bulk) RefreshActions();
        };
        select.CheckedChanged += (_, _) =>
        {
            bulk = true;
            _files.BeginUpdate();
            try
            {
                foreach (ListViewItem row in _files.Items) row.Checked = select.Checked;
            }
            finally { _files.EndUpdate(); }
            bulk = false;
            RefreshActions();
        };
        tabs.SelectedIndexChanged += (_, _) => RefreshActions();
        RefreshActions();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.Apply(this);
    }
}
