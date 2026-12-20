namespace ReShadeCentralized;

internal static class ListViewport {
    public static void Replace<T>(ListBox list, T[] items, Func<T, string> key, StringComparer comparer,
        int missingSelection = -1, Action? updateExtent = null) where T : class {
        int topIndex = list.TopIndex;
        string? selected = list.SelectedItem is T selection ? key(selection) : null;
        string? top = topIndex >= 0 && topIndex < list.Items.Count ? key((T)list.Items[topIndex]!) : null;

        list.BeginUpdate();
        try {
            list.Items.Clear();
            list.Items.AddRange(items);
            updateExtent?.Invoke();
            if (items.Length == 0)
                return;

            int selectedIndex = Find(selected);
            list.SelectedIndex = selectedIndex >= 0 ? selectedIndex : missingSelection;
            int restoredTop = selectedIndex < 0 && missingSelection >= 0 ? missingSelection : Find(top);
            list.TopIndex = restoredTop >= 0 ? restoredTop : Math.Clamp(topIndex, 0, items.Length - 1);
        } finally {
            list.EndUpdate();
        }

        int Find(string? value) => Array.FindIndex(items, item => comparer.Equals(key(item), value));
    }
}
