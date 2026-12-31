using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

internal enum TaskSubView
{
    List,
    Detail
}

internal enum TaskLoadState
{
    Idle,
    Loading,
    Ready,
    Error
}

internal enum TaskSortMode
{
    Recent,
    Fresh,
    Total
}

internal enum TaskRunScope
{
    Direct,
    Delegated
}

internal enum TaskFilterKind
{
    All,
    Provider,
    Account
}

internal enum TaskRowStatus
{
    Complete,
    Partial,
    Unavailable
}

internal sealed class TaskFilterSpec
{
    public TaskFilterKind Kind;
    public string Provider;
    public string InstanceId;
    public string DisplayLabel;

    public static TaskFilterSpec CreateAll()
    {
        return new TaskFilterSpec
        {
            Kind = TaskFilterKind.All,
            Provider = string.Empty,
            InstanceId = string.Empty,
            DisplayLabel = "All"
        };
    }

    public bool Matches(TaskUsageRow row)
    {
        if (row == null)
        {
            return false;
        }
        if (Kind == TaskFilterKind.All)
        {
            return true;
        }
        if (Kind == TaskFilterKind.Provider)
        {
            return string.Equals((row.Provider ?? string.Empty).Trim(), Provider ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        string rowInst = (row.InstanceId ?? string.Empty).Trim();
        if (!string.Equals(rowInst, InstanceId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(Provider) && !string.IsNullOrEmpty(row.Provider))
        {
            return string.Equals(row.Provider.Trim(), Provider, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    public bool EqualsSpec(TaskFilterSpec other)
    {
        if (other == null || Kind != other.Kind)
        {
            return false;
        }
        if (Kind == TaskFilterKind.All)
        {
            return true;
        }
        if (Kind == TaskFilterKind.Provider)
        {
            return string.Equals(Provider ?? string.Empty, other.Provider ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(InstanceId ?? string.Empty, other.InstanceId ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Provider ?? string.Empty, other.Provider ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class TaskUsageView : IDisposable
{
    const int VisibleRowCount = 4;
    const int RowHeight = 35;
    const int ControlStripHeight = 20;
    const int ScrollbarReserve = 8;

    static readonly Color ColorSurfaceHover = Color.FromArgb(20, 20, 24);
    static readonly Color ColorSurfacePressed = Color.FromArgb(34, 34, 40);
    static readonly Color ColorControlBg = Color.FromArgb(18, 18, 22);
    static readonly Color ColorControlBorder = Color.FromArgb(40, 40, 46);
    static readonly Color ColorPillActiveBg = Color.FromArgb(244, 244, 248);
    static readonly Color ColorPillActiveText = Color.FromArgb(8, 8, 10);
    static readonly Color ColorBarTrack = Color.FromArgb(32, 32, 36);
    static readonly Color ColorBarTrackUnavailable = Color.FromArgb(20, 20, 24);
    static readonly Color ColorBarFillComplete = Color.FromArgb(250, 250, 252);
    static readonly Color ColorBarFillPartial = Color.FromArgb(164, 164, 174);
    static readonly Color ColorTextPrimary = Color.FromArgb(248, 248, 250);
    static readonly Color ColorTextSecondary = Color.FromArgb(184, 184, 192);
    static readonly Color ColorTextMuted = Color.FromArgb(118, 118, 126);
    static readonly Color ColorFocusRing = Color.FromArgb(164, 164, 174);
    static readonly Color ColorCardBg = Color.FromArgb(14, 14, 17);
    static readonly Color ColorCardBorder = Color.FromArgb(34, 34, 40);
    static readonly Color ColorCtaSecondaryBg = Color.FromArgb(28, 28, 32);
    static readonly Color ColorCtaSecondaryHover = Color.FromArgb(40, 40, 46);
    static readonly Color ColorCtaSecondaryPressed = Color.FromArgb(52, 52, 58);

    static readonly string[] CanonicalProviders = new string[] { "Codex", "Antigravity", "Claude", "Gemini" };

    internal enum BodyZoneKind
    {
        None,
        FilterDropdown,
        ScopeDirect,
        ScopeDelegated,
        SortRecent,
        SortFresh,
        SortTotal,
        Row,
        ScrollbarTrack,
        ActionButton,
        DetailRelatedLink
    }

    internal struct BodyHit
    {
        public BodyZoneKind Kind;
        public int RowIndex;

        public bool IsSame(BodyHit other)
        {
            return Kind == other.Kind && RowIndex == other.RowIndex;
        }
    }

    readonly Font rowTitleFont;
    readonly Font metricFont;
    readonly Font metaFont;
    readonly Font metaBoldFont;
    readonly Font detailTitleFont;
    readonly Font detailSummaryFont;
    readonly Font detailValueFont;
    readonly Font buttonFont;

    readonly List<TaskUsageRow> allRows = new List<TaskUsageRow>();
    readonly List<TaskUsageRow> visibleRows = new List<TaskUsageRow>();

    TaskSubView subView = TaskSubView.List;
    TaskLoadState loadState = TaskLoadState.Idle;
    string errorMessage = string.Empty;
    TaskSortMode sortMode = TaskSortMode.Recent;
    TaskRunScope runScope = TaskRunScope.Direct;
    TaskFilterSpec activeFilter = TaskFilterSpec.CreateAll();

    int scrollOffset;
    int selectedVisibleIndex = -1;
    string selectedRowId;
    TaskUsageRow detailRow;
    long currentComparisonMax;
    int directMatchCount;
    int delegatedMatchCount;

    BodyHit hoverHit;
    BodyHit pressedHit;
    BodyHit focusHit;
    bool scrollbarDragging;
    int scrollbarDragGrabOffset;
    Rectangle lastBodyRect;
    Rectangle lastThumbRect;
    Rectangle lastTrackRect;

    internal Func<string, string> ResolveAccountNameFn = null;
    internal Action RequestInvalidateFn = null;
    internal Action RequestRefreshFn = null;
    internal Action<Rectangle> OpenFilterMenuFn = null;
    internal Action<string> UpdateToolTipFn = null;
    internal Func<DateTime> UtcNowFn = null;

    public TaskUsageView()
    {
        rowTitleFont = new Font("Segoe UI", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel);
        metricFont = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        metaFont = new Font("Segoe UI", 10f, FontStyle.Regular, GraphicsUnit.Pixel);
        metaBoldFont = new Font("Segoe UI", 10f, FontStyle.Bold, GraphicsUnit.Pixel);
        detailTitleFont = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        detailSummaryFont = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        detailValueFont = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Pixel);
        buttonFont = new Font("Segoe UI", 11f, FontStyle.Bold, GraphicsUnit.Pixel);
    }

    internal TaskSubView SubView { get { return subView; } }
    internal TaskLoadState LoadState { get { return loadState; } }
    internal TaskSortMode SortMode { get { return sortMode; } }
    internal TaskRunScope RunScope { get { return runScope; } }
    internal TaskFilterSpec ActiveFilter { get { return activeFilter; } }
    internal int ScrollOffset { get { return scrollOffset; } }
    internal int SelectedVisibleIndex { get { return selectedVisibleIndex; } }
    internal int TotalRowCount { get { return allRows.Count; } }
    internal int VisibleRowTotal { get { return visibleRows.Count; } }
    internal int DirectCount { get { return directMatchCount; } }
    internal int DelegatedCount { get { return delegatedMatchCount; } }
    internal TaskUsageRow DetailRow { get { return detailRow; } }
    internal long ComparisonMax { get { return currentComparisonMax; } }
    internal bool HasFocusInBody { get { return focusHit.Kind != BodyZoneKind.None; } }

    public void Dispose()
    {
        rowTitleFont.Dispose();
        metricFont.Dispose();
        metaFont.Dispose();
        metaBoldFont.Dispose();
        detailTitleFont.Dispose();
        detailSummaryFont.Dispose();
        detailValueFont.Dispose();
        buttonFont.Dispose();
    }

    internal void SetLoading()
    {
        loadState = TaskLoadState.Loading;
        errorMessage = string.Empty;
        NotifyInvalidate();
    }

    internal void SetRows(TaskUsageRow[] rows)
    {
        allRows.Clear();
        if (rows != null)
        {
            for (int i = 0; i < rows.Length; i++)
            {
                if (rows[i] != null)
                {
                    allRows.Add(rows[i]);
                }
            }
        }
        loadState = TaskLoadState.Ready;
        errorMessage = string.Empty;
        RebuildFilteredRows(true);

        if (subView == TaskSubView.Detail && detailRow != null)
        {
            TaskUsageRow updated = FindRowById(detailRow.Id);
            if (updated != null)
            {
                detailRow = updated;
            }
            else
            {
                subView = TaskSubView.List;
                detailRow = null;
            }
        }

        NotifyInvalidate();
    }

    internal void SetError(string message)
    {
        errorMessage = string.IsNullOrWhiteSpace(message)
            ? "Could not read local T3 task usage. Try again."
            : NormalizeWhitespace(message);
        loadState = TaskLoadState.Error;
        NotifyInvalidate();
    }

    internal void ClearTransientPointerState()
    {
        hoverHit = new BodyHit();
        pressedHit = new BodyHit();
        scrollbarDragging = false;
    }

    internal void ClearBodyFocus()
    {
        focusHit = new BodyHit();
    }

    internal void BackToList()
    {
        if (subView == TaskSubView.List)
        {
            return;
        }
        subView = TaskSubView.List;
        detailRow = null;
        hoverHit = new BodyHit();
        pressedHit = new BodyHit();
        focusHit = new BodyHit();
        NotifyToolTip(string.Empty);
        NotifyInvalidate();
    }

    internal void OpenRowDetail(TaskUsageRow row)
    {
        if (row == null)
        {
            return;
        }
        detailRow = row;
        selectedRowId = row.Id;
        subView = TaskSubView.Detail;
        hoverHit = new BodyHit();
        pressedHit = new BodyHit();
        focusHit = new BodyHit();
        NotifyToolTip(string.Empty);
        NotifyInvalidate();
    }

    internal void SetSortMode(TaskSortMode mode)
    {
        if (sortMode == mode)
        {
            return;
        }
        sortMode = mode;
        scrollOffset = 0;
        RebuildFilteredRows(true);
        NotifyInvalidate();
    }

    internal void SetRunScope(TaskRunScope scope)
    {
        if (runScope == scope)
        {
            return;
        }
        runScope = scope;
        scrollOffset = 0;
        RebuildFilteredRows(false);
        NotifyInvalidate();
    }

    internal void SetFilter(TaskFilterSpec spec)
    {
        TaskFilterSpec next = spec ?? TaskFilterSpec.CreateAll();
        if (activeFilter.EqualsSpec(next))
        {
            return;
        }
        activeFilter = next;
        scrollOffset = 0;
        RebuildFilteredRows(false);
        NotifyInvalidate();
    }

    internal TaskUsageRow[] GetVisibleRowsSnapshot()
    {
        return visibleRows.ToArray();
    }

    internal List<TaskFilterSpec> BuildFilterOptions(out int[] counts)
    {
        List<TaskFilterSpec> result = new List<TaskFilterSpec>();
        List<int> countList = new List<int>();

        result.Add(TaskFilterSpec.CreateAll());
        countList.Add(allRows.Count);

        Dictionary<string, int> providerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        List<string> providerOrder = new List<string>();
        Dictionary<string, TaskFilterSpec> accountSpecs = new Dictionary<string, TaskFilterSpec>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> accountCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        List<string> accountOrder = new List<string>();

        for (int i = 0; i < allRows.Count; i++)
        {
            TaskUsageRow row = allRows[i];
            string p = NormalizeProviderName(row.Provider);
            if (!string.IsNullOrEmpty(p))
            {
                int pc;
                if (!providerCounts.TryGetValue(p, out pc))
                {
                    providerOrder.Add(p);
                }
                providerCounts[p] = pc + 1;
            }

            string inst = (row.InstanceId ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(inst))
            {
                string key = p + "\n" + inst;
                int ac;
                if (!accountCounts.TryGetValue(key, out ac))
                {
                    accountOrder.Add(key);
                    accountSpecs[key] = new TaskFilterSpec
                    {
                        Kind = TaskFilterKind.Account,
                        Provider = p,
                        InstanceId = inst,
                        DisplayLabel = FormatAccountLabel(p, inst)
                    };
                }
                accountCounts[key] = ac + 1;
            }
        }

        providerOrder.Sort(CompareProviderNames);
        for (int i = 0; i < providerOrder.Count; i++)
        {
            string p = providerOrder[i];
            result.Add(new TaskFilterSpec
            {
                Kind = TaskFilterKind.Provider,
                Provider = p,
                InstanceId = string.Empty,
                DisplayLabel = p
            });
            countList.Add(providerCounts[p]);
        }

        for (int i = 0; i < accountOrder.Count; i++)
        {
            string key = accountOrder[i];
            result.Add(accountSpecs[key]);
            countList.Add(accountCounts[key]);
        }

        counts = countList.ToArray();
        return result;
    }

    internal void Paint(Graphics g, Rectangle bodyRect, bool keyboardFocusActive)
    {
        lastBodyRect = bodyRect;

        if (subView == TaskSubView.Detail && detailRow != null)
        {
            PaintDetail(g, bodyRect, detailRow, keyboardFocusActive);
            return;
        }

        PaintControlStrip(g, bodyRect, keyboardFocusActive);

        Rectangle listRect = GetListViewportRect(bodyRect);
        if (loadState == TaskLoadState.Loading && allRows.Count == 0)
        {
            PaintLoadingState(g, listRect);
            return;
        }
        if (loadState == TaskLoadState.Error && allRows.Count == 0)
        {
            PaintErrorState(g, listRect, keyboardFocusActive);
            return;
        }
        if (visibleRows.Count == 0)
        {
            PaintEmptyState(g, listRect, keyboardFocusActive);
            return;
        }

        PaintTaskRows(g, listRect, keyboardFocusActive);
    }

    internal bool HandleMouseMove(Point pt, Rectangle bodyRect, bool filterMenuOpen, out Cursor cursor)
    {
        lastBodyRect = bodyRect;
        if (scrollbarDragging)
        {
            UpdateScrollFromDragY(pt.Y);
            cursor = Cursors.Hand;
            return true;
        }

        BodyHit next = HitTest(pt, bodyRect);
        cursor = next.Kind == BodyZoneKind.None ? Cursors.Default : Cursors.Hand;
        if (!next.IsSame(hoverHit))
        {
            hoverHit = next;
            UpdateHoverToolTip(next, filterMenuOpen);
            NotifyInvalidate();
            return true;
        }
        return false;
    }

    internal bool HandleMouseDown(Point pt, Rectangle bodyRect)
    {
        lastBodyRect = bodyRect;
        BodyHit hit = HitTest(pt, bodyRect);
        if (hit.Kind == BodyZoneKind.ScrollbarTrack)
        {
            if (lastThumbRect.Contains(pt))
            {
                scrollbarDragging = true;
                scrollbarDragGrabOffset = pt.Y - lastThumbRect.Y;
            }
            else
            {
                JumpScrollToTrackY(pt.Y);
                scrollbarDragging = true;
                scrollbarDragGrabOffset = lastThumbRect.Height / 2;
            }
            pressedHit = hit;
            NotifyInvalidate();
            return true;
        }

        if (!hit.IsSame(pressedHit))
        {
            pressedHit = hit;
            NotifyInvalidate();
        }
        return hit.Kind != BodyZoneKind.None;
    }

    internal bool HandleMouseUp(Point pt, Rectangle bodyRect)
    {
        lastBodyRect = bodyRect;
        if (scrollbarDragging)
        {
            scrollbarDragging = false;
            pressedHit = new BodyHit();
            NotifyInvalidate();
            return true;
        }

        BodyHit released = HitTest(pt, bodyRect);
        BodyHit target = pressedHit;
        pressedHit = new BodyHit();
        NotifyInvalidate();

        if (target.Kind != BodyZoneKind.None && target.IsSame(released))
        {
            ActivateBodyHit(target, bodyRect);
            return true;
        }
        return false;
    }

    internal bool HandleMouseWheel(int delta)
    {
        if (subView != TaskSubView.List || visibleRows.Count <= VisibleRowCount)
        {
            return false;
        }
        int step = delta > 0 ? -1 : 1;
        return SetScrollOffset(scrollOffset + step);
    }

    internal bool HandleKey(Keys keyData, Rectangle bodyRect, out bool wantsFocusToHeader)
    {
        lastBodyRect = bodyRect;
        wantsFocusToHeader = false;

        if (subView == TaskSubView.Detail)
        {
            if (keyData == Keys.Back || keyData == (Keys.Alt | Keys.Left) || keyData == Keys.Escape)
            {
                BackToList();
                return true;
            }
            if ((keyData == Keys.Enter || keyData == Keys.Space) && focusHit.Kind == BodyZoneKind.DetailRelatedLink)
            {
                ActivateDetailRelatedLink();
                return true;
            }
            return false;
        }

        if (keyData == Keys.Down)
        {
            MoveRowSelection(1);
            return true;
        }
        if (keyData == Keys.Up)
        {
            MoveRowSelection(-1);
            return true;
        }
        if (keyData == Keys.PageDown)
        {
            MoveRowSelection(VisibleRowCount);
            return true;
        }
        if (keyData == Keys.PageUp)
        {
            MoveRowSelection(-VisibleRowCount);
            return true;
        }
        if (keyData == Keys.Home)
        {
            SelectVisibleIndex(0);
            return true;
        }
        if (keyData == Keys.End)
        {
            SelectVisibleIndex(visibleRows.Count - 1);
            return true;
        }
        if (keyData == Keys.Enter || keyData == Keys.Space)
        {
            if (focusHit.Kind != BodyZoneKind.None && focusHit.Kind != BodyZoneKind.Row)
            {
                ActivateBodyHit(focusHit, bodyRect);
                return true;
            }
            if (selectedVisibleIndex >= 0 && selectedVisibleIndex < visibleRows.Count)
            {
                OpenRowDetail(visibleRows[selectedVisibleIndex]);
                return true;
            }
        }
        return false;
    }

    internal bool CycleBodyFocus(int delta, Rectangle bodyRect, bool enterFromHeader)
    {
        lastBodyRect = bodyRect;
        List<BodyHit> order = GetFocusableZones(bodyRect);
        if (order.Count == 0)
        {
            focusHit = new BodyHit();
            return false;
        }

        if (enterFromHeader)
        {
            focusHit = delta >= 0 ? order[0] : order[order.Count - 1];
            EnsureFocusRowSelected();
            NotifyInvalidate();
            return true;
        }

        int idx = -1;
        for (int i = 0; i < order.Count; i++)
        {
            if (order[i].IsSame(focusHit))
            {
                idx = i;
                break;
            }
        }

        int nextIdx = idx + (delta >= 0 ? 1 : -1);
        if (nextIdx < 0 || nextIdx >= order.Count)
        {
            focusHit = new BodyHit();
            NotifyInvalidate();
            return false;
        }

        focusHit = order[nextIdx];
        EnsureFocusRowSelected();
        NotifyInvalidate();
        return true;
    }

    void EnsureFocusRowSelected()
    {
        if (focusHit.Kind == BodyZoneKind.Row && focusHit.RowIndex >= 0 && focusHit.RowIndex < visibleRows.Count)
        {
            selectedVisibleIndex = focusHit.RowIndex;
            selectedRowId = visibleRows[selectedVisibleIndex].Id;
        }
    }

    List<BodyHit> GetFocusableZones(Rectangle bodyRect)
    {
        List<BodyHit> list = new List<BodyHit>();
        if (subView == TaskSubView.Detail)
        {
            if (detailRow != null && !GetDetailRelatedLinkRect(bodyRect, detailRow).IsEmpty)
            {
                list.Add(new BodyHit { Kind = BodyZoneKind.DetailRelatedLink });
            }
            return list;
        }

        list.Add(new BodyHit { Kind = BodyZoneKind.FilterDropdown });
        list.Add(new BodyHit { Kind = BodyZoneKind.ScopeDirect });
        list.Add(new BodyHit { Kind = BodyZoneKind.ScopeDelegated });
        list.Add(new BodyHit { Kind = BodyZoneKind.SortRecent });
        list.Add(new BodyHit { Kind = BodyZoneKind.SortFresh });
        list.Add(new BodyHit { Kind = BodyZoneKind.SortTotal });

        if (visibleRows.Count > 0)
        {
            int targetIdx = selectedVisibleIndex >= 0 && selectedVisibleIndex < visibleRows.Count
                ? selectedVisibleIndex
                : Math.Min(scrollOffset, visibleRows.Count - 1);
            list.Add(new BodyHit { Kind = BodyZoneKind.Row, RowIndex = targetIdx });
        }
        else if (!GetActionButtonRect(GetListViewportRect(bodyRect)).IsEmpty)
        {
            list.Add(new BodyHit { Kind = BodyZoneKind.ActionButton });
        }
        return list;
    }

    void MoveRowSelection(int delta)
    {
        if (visibleRows.Count == 0)
        {
            return;
        }
        int baseIdx = selectedVisibleIndex;
        if (baseIdx < 0 || baseIdx >= visibleRows.Count)
        {
            baseIdx = delta > 0 ? -1 : visibleRows.Count;
        }
        int nextIdx = Math.Max(0, Math.Min(visibleRows.Count - 1, baseIdx + delta));
        SelectVisibleIndex(nextIdx);
    }

    void SelectVisibleIndex(int index)
    {
        if (visibleRows.Count == 0)
        {
            selectedVisibleIndex = -1;
            selectedRowId = null;
            return;
        }
        int clamped = Math.Max(0, Math.Min(visibleRows.Count - 1, index));
        selectedVisibleIndex = clamped;
        selectedRowId = visibleRows[clamped].Id;
        focusHit = new BodyHit { Kind = BodyZoneKind.Row, RowIndex = clamped };

        if (clamped < scrollOffset)
        {
            scrollOffset = clamped;
        }
        else if (clamped >= scrollOffset + VisibleRowCount)
        {
            scrollOffset = clamped - VisibleRowCount + 1;
        }
        ClampScrollOffset();
        NotifyInvalidate();
    }

    void ActivateBodyHit(BodyHit hit, Rectangle bodyRect)
    {
        if (hit.Kind == BodyZoneKind.FilterDropdown)
        {
            Rectangle filterRect = GetFilterRect(bodyRect);
            Action<Rectangle> openFn = OpenFilterMenuFn;
            if (openFn != null)
            {
                openFn(filterRect);
            }
            return;
        }
        if (hit.Kind == BodyZoneKind.ScopeDirect)
        {
            SetRunScope(TaskRunScope.Direct);
            return;
        }
        if (hit.Kind == BodyZoneKind.ScopeDelegated)
        {
            SetRunScope(TaskRunScope.Delegated);
            return;
        }
        if (hit.Kind == BodyZoneKind.SortRecent)
        {
            SetSortMode(TaskSortMode.Recent);
            return;
        }
        if (hit.Kind == BodyZoneKind.SortFresh)
        {
            SetSortMode(TaskSortMode.Fresh);
            return;
        }
        if (hit.Kind == BodyZoneKind.SortTotal)
        {
            SetSortMode(TaskSortMode.Total);
            return;
        }
        if (hit.Kind == BodyZoneKind.Row && hit.RowIndex >= 0 && hit.RowIndex < visibleRows.Count)
        {
            selectedVisibleIndex = hit.RowIndex;
            OpenRowDetail(visibleRows[hit.RowIndex]);
            return;
        }
        if (hit.Kind == BodyZoneKind.ActionButton)
        {
            ActivateEmptyOrErrorAction();
            return;
        }
        if (hit.Kind == BodyZoneKind.DetailRelatedLink)
        {
            ActivateDetailRelatedLink();
        }
    }

    void ActivateEmptyOrErrorAction()
    {
        if (loadState == TaskLoadState.Error || allRows.Count == 0)
        {
            Action refreshFn = RequestRefreshFn;
            if (refreshFn != null)
            {
                refreshFn();
            }
            return;
        }

        if (runScope == TaskRunScope.Direct && delegatedMatchCount > 0)
        {
            SetRunScope(TaskRunScope.Delegated);
            return;
        }
        if (runScope == TaskRunScope.Delegated && directMatchCount > 0)
        {
            SetRunScope(TaskRunScope.Direct);
            return;
        }
        if (activeFilter.Kind != TaskFilterKind.All)
        {
            SetFilter(TaskFilterSpec.CreateAll());
        }
    }

    void ActivateDetailRelatedLink()
    {
        if (detailRow == null)
        {
            return;
        }
        if (detailRow.Delegated && !string.IsNullOrEmpty(detailRow.ParentId))
        {
            TaskUsageRow parent = FindRowById(detailRow.ParentId);
            if (parent != null)
            {
                OpenRowDetail(parent);
            }
            return;
        }
        if (!detailRow.Delegated && CountDelegatedChildren(detailRow.Id) > 0)
        {
            subView = TaskSubView.List;
            detailRow = null;
            runScope = TaskRunScope.Delegated;
            scrollOffset = 0;
            RebuildFilteredRows(false);
            NotifyInvalidate();
        }
    }

    void PaintControlStrip(Graphics g, Rectangle bodyRect, bool keyboardFocusActive)
    {
        Rectangle filterRect;
        Rectangle directRect;
        Rectangle delegatedRect;
        Rectangle recentRect;
        Rectangle freshRect;
        Rectangle totalRect;
        ComputeControlStripLayout(bodyRect, out filterRect, out directRect, out delegatedRect, out recentRect, out freshRect, out totalRect);

        // Filter dropdown pill
        bool filterHover = hoverHit.Kind == BodyZoneKind.FilterDropdown;
        bool filterPress = pressedHit.Kind == BodyZoneKind.FilterDropdown;
        bool filterFocus = keyboardFocusActive && focusHit.Kind == BodyZoneKind.FilterDropdown;
        Color filterBg = filterPress ? ColorSurfacePressed : (filterHover ? ColorSurfaceHover : ColorControlBg);
        DrawPillShell(g, filterRect, 6f, filterBg, ColorControlBorder, filterFocus);

        Rectangle filterTextRect = new Rectangle(filterRect.X + 7, filterRect.Y, Math.Max(12, filterRect.Width - 20), filterRect.Height);
        string filterLabel = string.IsNullOrEmpty(activeFilter.DisplayLabel) ? "All" : activeFilter.DisplayLabel;
        TextRenderer.DrawText(
            g,
            filterLabel,
            activeFilter.Kind == TaskFilterKind.All ? metaFont : metaBoldFont,
            filterTextRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        float chevX = filterRect.Right - 11f;
        float chevY = filterRect.Y + filterRect.Height * 0.5f - 1.2f;
        using (Pen chevPen = new Pen(filterHover ? ColorTextPrimary : ColorTextMuted, 1.3f))
        {
            chevPen.StartCap = LineCap.Round;
            chevPen.EndCap = LineCap.Round;
            chevPen.LineJoin = LineJoin.Round;
            g.DrawLines(chevPen, new PointF[]
            {
                new PointF(chevX, chevY),
                new PointF(chevX + 2.8f, chevY + 2.8f),
                new PointF(chevX + 5.6f, chevY)
            });
        }

        // Scope segmented group: Direct | Delegated
        Rectangle scopeTrack = Rectangle.Union(directRect, delegatedRect);
        DrawPillShell(g, scopeTrack, 6f, ColorControlBg, ColorControlBorder, false);
        DrawSegmentItem(g, directRect, "Direct", runScope == TaskRunScope.Direct,
            hoverHit.Kind == BodyZoneKind.ScopeDirect, pressedHit.Kind == BodyZoneKind.ScopeDirect,
            keyboardFocusActive && focusHit.Kind == BodyZoneKind.ScopeDirect);

        string delegatedLabel = delegatedMatchCount > 0 && runScope != TaskRunScope.Delegated
            ? "Delegated"
            : "Delegated";
        DrawSegmentItem(g, delegatedRect, delegatedLabel, runScope == TaskRunScope.Delegated,
            hoverHit.Kind == BodyZoneKind.ScopeDelegated, pressedHit.Kind == BodyZoneKind.ScopeDelegated,
            keyboardFocusActive && focusHit.Kind == BodyZoneKind.ScopeDelegated);

        // Sort segmented group: Recent | Fresh | Total
        Rectangle sortTrack = Rectangle.Union(recentRect, totalRect);
        DrawPillShell(g, sortTrack, 6f, ColorControlBg, ColorControlBorder, false);
        DrawSegmentItem(g, recentRect, "Recent", sortMode == TaskSortMode.Recent,
            hoverHit.Kind == BodyZoneKind.SortRecent, pressedHit.Kind == BodyZoneKind.SortRecent,
            keyboardFocusActive && focusHit.Kind == BodyZoneKind.SortRecent);
        DrawSegmentItem(g, freshRect, "Fresh", sortMode == TaskSortMode.Fresh,
            hoverHit.Kind == BodyZoneKind.SortFresh, pressedHit.Kind == BodyZoneKind.SortFresh,
            keyboardFocusActive && focusHit.Kind == BodyZoneKind.SortFresh);
        DrawSegmentItem(g, totalRect, "Total", sortMode == TaskSortMode.Total,
            hoverHit.Kind == BodyZoneKind.SortTotal, pressedHit.Kind == BodyZoneKind.SortTotal,
            keyboardFocusActive && focusHit.Kind == BodyZoneKind.SortTotal);
    }

    void DrawSegmentItem(Graphics g, Rectangle rect, string label, bool active, bool hovered, bool pressed, bool focused)
    {
        if (active)
        {
            Rectangle inner = new Rectangle(rect.X + 1, rect.Y + 1, Math.Max(4, rect.Width - 2), Math.Max(4, rect.Height - 2));
            using (GraphicsPath path = MakeRoundedRect(inner, 5f))
            using (SolidBrush fill = new SolidBrush(ColorPillActiveBg))
            {
                g.FillPath(fill, path);
            }
        }
        else if (hovered || pressed)
        {
            Rectangle inner = new Rectangle(rect.X + 1, rect.Y + 1, Math.Max(4, rect.Width - 2), Math.Max(4, rect.Height - 2));
            using (GraphicsPath path = MakeRoundedRect(inner, 5f))
            using (SolidBrush fill = new SolidBrush(pressed ? ColorSurfacePressed : ColorSurfaceHover))
            {
                g.FillPath(fill, path);
            }
        }

        if (focused)
        {
            using (GraphicsPath path = MakeRoundedRect(rect, 5f))
            using (Pen pen = new Pen(ColorFocusRing, 1f))
            {
                g.DrawPath(pen, path);
            }
        }

        Color fg = active ? ColorPillActiveText : (hovered ? ColorTextPrimary : ColorTextSecondary);
        TextRenderer.DrawText(
            g,
            label,
            active ? metaBoldFont : metaFont,
            rect,
            fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    void PaintTaskRows(Graphics g, Rectangle listRect, bool keyboardFocusActive)
    {
        bool needsScroll = visibleRows.Count > VisibleRowCount;
        int rowW = needsScroll ? (listRect.Width - ScrollbarReserve) : listRect.Width;
        DateTime nowUtc = GetUtcNow();

        int count = Math.Min(VisibleRowCount, visibleRows.Count - scrollOffset);
        for (int i = 0; i < count; i++)
        {
            int idx = scrollOffset + i;
            TaskUsageRow row = visibleRows[idx];
            int rowY = listRect.Y + i * RowHeight;
            Rectangle rowRect = new Rectangle(listRect.X, rowY, rowW, RowHeight - 1);

            bool hovered = hoverHit.Kind == BodyZoneKind.Row && hoverHit.RowIndex == idx;
            bool pressed = pressedHit.Kind == BodyZoneKind.Row && pressedHit.RowIndex == idx;
            bool selected = idx == selectedVisibleIndex && keyboardFocusActive;
            bool focused = keyboardFocusActive && focusHit.Kind == BodyZoneKind.Row && focusHit.RowIndex == idx;

            if (pressed || hovered || selected || focused)
            {
                Rectangle highlightRect = new Rectangle(rowRect.X - 4, rowRect.Y, rowRect.Width + 8, rowRect.Height);
                using (GraphicsPath path = MakeRoundedRect(highlightRect, 6f))
                {
                    if (pressed || hovered || selected)
                    {
                        using (SolidBrush fill = new SolidBrush(pressed ? ColorSurfacePressed : ColorSurfaceHover))
                        {
                            g.FillPath(fill, path);
                        }
                    }
                    if (focused)
                    {
                        using (Pen pen = new Pen(ColorFocusRing, 1f))
                        {
                            g.DrawPath(pen, path);
                        }
                    }
                }
            }

            TaskRowStatus status = ParseRowStatus(row.Status);
            string metricText = FormatRowMetric(row, status, sortMode);
            Color metricColor = status == TaskRowStatus.Unavailable
                ? ColorTextMuted
                : (status == TaskRowStatus.Partial ? ColorTextSecondary : ColorTextPrimary);

            Size metricSize = TextRenderer.MeasureText(
                metricText,
                metricFont,
                new Size(120, 15),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int metricW = Math.Min(96, Math.Max(34, metricSize.Width + 2));

            Rectangle titleRect = new Rectangle(rowRect.X, rowY + 2, Math.Max(40, rowW - metricW - 8), 15);
            Rectangle metricRect = new Rectangle(rowRect.X + rowW - metricW, rowY + 2, metricW, 15);

            string title = string.IsNullOrWhiteSpace(row.Title) ? "Untitled task" : row.Title.Trim();
            TextRenderer.DrawText(
                g,
                title,
                rowTitleFont,
                titleRect,
                ColorTextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            TextRenderer.DrawText(
                g,
                metricText,
                status == TaskRowStatus.Unavailable ? metaFont : metricFont,
                metricRect,
                metricColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            // Line 2: Provider, relative time, explicit delegated/partial/unavailable state, secondary token hint
            string provider = string.IsNullOrWhiteSpace(row.Provider) ? "Unknown" : row.Provider.Trim();
            string timeText = FormatRelativeTime(row.CompletedUtc, nowUtc);
            string leftMeta = provider + " · " + timeText;
            if (row.Delegated)
            {
                leftMeta += " · Delegated";
            }
            if (status == TaskRowStatus.Partial)
            {
                leftMeta += " · Partial";
            }

            string rightMeta = string.Empty;
            if (status == TaskRowStatus.Unavailable)
            {
                rightMeta = "No token data";
            }
            else if (sortMode == TaskSortMode.Total && row.Fresh != row.Total)
            {
                rightMeta = FormatCompactTokens(row.Fresh) + " fresh";
            }
            else if (sortMode != TaskSortMode.Total && row.Total != row.Fresh)
            {
                rightMeta = FormatCompactTokens(row.Total) + " total";
            }

            int rightMetaW = 0;
            if (!string.IsNullOrEmpty(rightMeta))
            {
                Size rmSize = TextRenderer.MeasureText(
                    rightMeta,
                    metaFont,
                    new Size(100, 12),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                rightMetaW = Math.Min(86, rmSize.Width + 2);
            }

            Rectangle leftMetaRect = new Rectangle(rowRect.X, rowY + 17, Math.Max(40, rowW - (rightMetaW > 0 ? rightMetaW + 6 : 0)), 12);
            Color leftMetaColor = status == TaskRowStatus.Partial ? ColorTextSecondary : ColorTextMuted;
            TextRenderer.DrawText(
                g,
                leftMeta,
                metaFont,
                leftMetaRect,
                leftMetaColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            if (rightMetaW > 0)
            {
                Rectangle rightMetaRect = new Rectangle(rowRect.X + rowW - rightMetaW, rowY + 17, rightMetaW, 12);
                TextRenderer.DrawText(
                    g,
                    rightMeta,
                    metaFont,
                    rightMetaRect,
                    ColorTextMuted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            // Line 3: relative usage comparison bar (never a quota % estimate)
            RectangleF barRect = new RectangleF(rowRect.X, rowY + 30.5f, rowW, 2.5f);
            float ratio = ComputeRelativeBarRatio(row, currentComparisonMax, sortMode);
            DrawRelativeComparisonBar(g, barRect, ratio, status);
        }

        if (needsScroll)
        {
            PaintScrollbar(g, listRect);
        }
        else
        {
            lastTrackRect = Rectangle.Empty;
            lastThumbRect = Rectangle.Empty;
        }
    }

    void PaintScrollbar(Graphics g, Rectangle listRect)
    {
        int trackX = listRect.Right - 4;
        int trackY = listRect.Y + 2;
        int trackH = VisibleRowCount * RowHeight - 4;
        lastTrackRect = new Rectangle(trackX - 2, trackY, 7, trackH);

        int maxOffset = Math.Max(1, visibleRows.Count - VisibleRowCount);
        float visibleFraction = (float)VisibleRowCount / (float)visibleRows.Count;
        int thumbH = Math.Max(18, (int)Math.Round(trackH * visibleFraction));
        int travel = Math.Max(1, trackH - thumbH);
        int thumbY = trackY + (int)Math.Round(travel * ((float)scrollOffset / (float)maxOffset));
        lastThumbRect = new Rectangle(trackX - 2, thumbY, 7, thumbH);

        RectangleF visualTrack = new RectangleF(trackX, trackY, 2.5f, trackH);
        using (GraphicsPath trackPath = MakeRoundedRect(visualTrack, 1.25f))
        using (SolidBrush trackBrush = new SolidBrush(Color.FromArgb(24, 24, 28)))
        {
            g.FillPath(trackBrush, trackPath);
        }

        bool active = scrollbarDragging || hoverHit.Kind == BodyZoneKind.ScrollbarTrack;
        RectangleF visualThumb = new RectangleF(trackX, thumbY, 2.5f, thumbH);
        using (GraphicsPath thumbPath = MakeRoundedRect(visualThumb, 1.25f))
        using (SolidBrush thumbBrush = new SolidBrush(active ? ColorTextSecondary : ColorTextMuted))
        {
            g.FillPath(thumbBrush, thumbPath);
        }
    }

    void PaintLoadingState(Graphics g, Rectangle listRect)
    {
        using (SolidBrush skeleton = new SolidBrush(Color.FromArgb(20, 20, 24)))
        {
            for (int i = 0; i < 3; i++)
            {
                int y = listRect.Y + i * RowHeight;
                using (GraphicsPath p1 = MakeRoundedRect(new RectangleF(listRect.X, y + 4, listRect.Width * (0.58f - i * 0.08f), 8f), 4f))
                    g.FillPath(skeleton, p1);
                using (GraphicsPath p2 = MakeRoundedRect(new RectangleF(listRect.X, y + 18, listRect.Width * 0.34f, 6f), 3f))
                    g.FillPath(skeleton, p2);
                using (GraphicsPath p3 = MakeRoundedRect(new RectangleF(listRect.X, y + 30, listRect.Width, 2.5f), 1.25f))
                    g.FillPath(skeleton, p3);
            }
        }

        Rectangle labelRect = new Rectangle(listRect.X, listRect.Bottom - 20, listRect.Width, 16);
        TextRenderer.DrawText(
            g,
            "Loading recent tasks...",
            metaFont,
            labelRect,
            ColorTextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    void PaintErrorState(Graphics g, Rectangle listRect, bool keyboardFocusActive)
    {
        Rectangle titleRect = new Rectangle(listRect.X, listRect.Y + 12, listRect.Width, 20);
        TextRenderer.DrawText(
            g,
            "Couldn't load recent tasks",
            detailTitleFont,
            titleRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        Rectangle detailRect = new Rectangle(listRect.X, listRect.Y + 36, listRect.Width, 42);
        TextRenderer.DrawText(
            g,
            errorMessage,
            rowTitleFont,
            detailRect,
            ColorTextMuted,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak);

        Rectangle btnRect = GetActionButtonRect(listRect);
        DrawSecondaryButton(g, btnRect, "Retry", keyboardFocusActive);
    }

    void PaintEmptyState(Graphics g, Rectangle listRect, bool keyboardFocusActive)
    {
        string title;
        string detail;
        string actionLabel = GetEmptyActionLabel();

        if (allRows.Count == 0)
        {
            title = "No recent tasks";
            detail = "Completed local T3 runs will appear here.";
        }
        else if (runScope == TaskRunScope.Delegated)
        {
            title = "No delegated runs";
            detail = activeFilter.Kind == TaskFilterKind.All
                ? "Subagent and delegated runs appear separately here."
                : ("No delegated runs matched " + activeFilter.DisplayLabel + ".");
        }
        else
        {
            title = "No matching tasks";
            detail = activeFilter.Kind == TaskFilterKind.All
                ? (delegatedMatchCount > 0 ? "Only delegated runs exist in the latest 200 runs." : "No direct runs found.")
                : ("No direct runs matched " + activeFilter.DisplayLabel + ".");
        }

        int titleY = string.IsNullOrEmpty(actionLabel) ? listRect.Y + 26 : listRect.Y + 12;
        Rectangle titleRect = new Rectangle(listRect.X, titleY, listRect.Width, 20);
        TextRenderer.DrawText(
            g,
            title,
            detailTitleFont,
            titleRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        Rectangle detailRect = new Rectangle(listRect.X, titleY + 24, listRect.Width, 40);
        TextRenderer.DrawText(
            g,
            detail,
            rowTitleFont,
            detailRect,
            ColorTextMuted,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak);

        if (!string.IsNullOrEmpty(actionLabel))
        {
            Rectangle btnRect = GetActionButtonRect(listRect);
            DrawSecondaryButton(g, btnRect, actionLabel, keyboardFocusActive);
        }
    }

    void PaintDetail(Graphics g, Rectangle bodyRect, TaskUsageRow row, bool keyboardFocusActive)
    {
        TaskRowStatus status = ParseRowStatus(row.Status);
        DateTime nowUtc = GetUtcNow();
        int x = bodyRect.X;
        int w = bodyRect.Width;

        // 1. Longer title (up to 2 lines)
        string title = string.IsNullOrWhiteSpace(row.Title) ? "Untitled task" : row.Title.Trim();
        Rectangle titleRect = new Rectangle(x, bodyRect.Y, w, 34);
        TextRenderer.DrawText(
            g,
            title,
            detailTitleFont,
            titleRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);

        // 2. Provider + Model line
        string provider = string.IsNullOrWhiteSpace(row.Provider) ? "Unknown" : row.Provider.Trim();
        string model = string.IsNullOrWhiteSpace(row.Model) ? "Model unknown" : row.Model.Trim();
        Rectangle modelRect = new Rectangle(x, bodyRect.Y + 36, w, 15);
        TextRenderer.DrawText(
            g,
            provider + " · " + model,
            rowTitleFont,
            modelRect,
            ColorTextSecondary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        // 3. Time + Status/Delegated badges line
        string timeLine = FormatDetailTimestamp(row.CompletedUtc, nowUtc);
        if (row.Delegated)
        {
            timeLine += " · Delegated";
        }
        if (status == TaskRowStatus.Partial)
        {
            timeLine += " · Partial";
        }
        else if (status == TaskRowStatus.Unavailable)
        {
            timeLine += " · Unavailable";
        }
        else
        {
            timeLine += " · Complete";
        }

        Rectangle timeRect = new Rectangle(x, bodyRect.Y + 52, w, 14);
        TextRenderer.DrawText(
            g,
            timeLine,
            metaFont,
            timeRect,
            status == TaskRowStatus.Complete ? ColorTextMuted : ColorTextSecondary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        // 4. Token summary card or Unavailable explanation
        if (status == TaskRowStatus.Unavailable)
        {
            Rectangle cardRect = new Rectangle(x, bodyRect.Y + 72, w, 68);
            DrawPillShell(g, cardRect, 8f, ColorCardBg, ColorCardBorder, false);

            Rectangle uTitleRect = new Rectangle(x + 12, cardRect.Y + 10, w - 24, 16);
            TextRenderer.DrawText(
                g,
                "Token usage unavailable",
                detailValueFont,
                uTitleRect,
                ColorTextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            Rectangle uDetailRect = new Rectangle(x + 12, cardRect.Y + 28, w - 24, 32);
            TextRenderer.DrawText(
                g,
                "No local token telemetry was recorded for this run.",
                rowTitleFont,
                uDetailRect,
                ColorTextMuted,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak);
        }
        else
        {
            Rectangle summaryCard = new Rectangle(x, bodyRect.Y + 70, w, 36);
            DrawPillShell(g, summaryCard, 7f, ColorCardBg, ColorCardBorder, false);

            int halfW = w / 2;
            DrawDetailMetricCell(g, new Rectangle(x + 10, summaryCard.Y + 4, halfW - 14, 28), "Fresh", FormatExactTokens(row.Fresh), true);
            DrawDetailMetricCell(g, new Rectangle(x + halfW + 4, summaryCard.Y + 4, halfW - 14, 28), "Total", FormatExactTokens(row.Total), true);
            if (status == TaskRowStatus.Partial)
            {
                Rectangle partialTagRect = new Rectangle(summaryCard.Right - 96, summaryCard.Y + 5, 88, 13);
                TextRenderer.DrawText(
                    g,
                    "Partial counts",
                    metaFont,
                    partialTagRect,
                    ColorTextSecondary,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            int colW = (w - 16) / 3;
            int brY = bodyRect.Y + 112;
            DrawDetailMetricCell(g, new Rectangle(x, brY, colW, 30), "Input", FormatExactTokens(row.Input), false);
            DrawDetailMetricCell(g, new Rectangle(x + colW + 8, brY, colW, 30), "Cached", FormatExactTokens(row.Cached), false);
            DrawDetailMetricCell(g, new Rectangle(x + (colW + 8) * 2, brY, colW, 30), "Output", FormatExactTokens(row.Output), false);
        }

        // 5. Footer: explicit partial note, account label, or parent/delegated link
        Rectangle footerRect = new Rectangle(x, bodyRect.Y + 148, w, 18);
        Rectangle linkRect = GetDetailRelatedLinkRect(bodyRect, row);
        if (!linkRect.IsEmpty)
        {
            string linkText = GetDetailRelatedLinkText(row);
            bool linkHover = hoverHit.Kind == BodyZoneKind.DetailRelatedLink;
            bool linkPress = pressedHit.Kind == BodyZoneKind.DetailRelatedLink;
            bool linkFocus = keyboardFocusActive && focusHit.Kind == BodyZoneKind.DetailRelatedLink;
            if (linkHover || linkPress || linkFocus)
            {
                Rectangle bgRect = new Rectangle(linkRect.X - 4, linkRect.Y, linkRect.Width + 8, linkRect.Height);
                DrawPillShell(g, bgRect, 5f, linkPress ? ColorSurfacePressed : ColorSurfaceHover, linkFocus ? ColorFocusRing : ColorCardBorder, linkFocus);
            }
            TextRenderer.DrawText(
                g,
                linkText,
                metaBoldFont,
                linkRect,
                ColorTextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
        else if (status == TaskRowStatus.Partial)
        {
            TextRenderer.DrawText(
                g,
                "Partial telemetry. Counts may be incomplete.",
                metaFont,
                footerRect,
                ColorTextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
        else
        {
            string footerText = BuildDetailFooterText(row);
            if (!string.IsNullOrEmpty(footerText))
            {
                TextRenderer.DrawText(
                    g,
                    footerText,
                    metaFont,
                    footerRect,
                    ColorTextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }
    }

    void DrawDetailMetricCell(Graphics g, Rectangle rect, string label, string value, bool large)
    {
        Rectangle labelRect = new Rectangle(rect.X, rect.Y, rect.Width, 12);
        Rectangle valueRect = new Rectangle(rect.X, rect.Y + 12, rect.Width, large ? 17 : 15);
        TextRenderer.DrawText(
            g,
            label,
            metaFont,
            labelRect,
            ColorTextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(
            g,
            value,
            large ? detailSummaryFont : detailValueFont,
            valueRect,
            ColorTextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    void DrawSecondaryButton(Graphics g, Rectangle rect, string label, bool keyboardFocusActive)
    {
        bool hovered = hoverHit.Kind == BodyZoneKind.ActionButton;
        bool pressed = pressedHit.Kind == BodyZoneKind.ActionButton;
        bool focused = keyboardFocusActive && focusHit.Kind == BodyZoneKind.ActionButton;

        Color bg = pressed ? ColorCtaSecondaryPressed : (hovered ? ColorCtaSecondaryHover : ColorCtaSecondaryBg);
        using (GraphicsPath path = MakeRoundedRect(rect, 7f))
        using (SolidBrush fill = new SolidBrush(bg))
        {
            g.FillPath(fill, path);
            if (focused)
            {
                using (Pen pen = new Pen(ColorFocusRing, 1.5f))
                {
                    g.DrawPath(pen, path);
                }
            }
        }

        TextRenderer.DrawText(
            g,
            label,
            buttonFont,
            rect,
            ColorTextPrimary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    static void DrawRelativeComparisonBar(Graphics g, RectangleF trackRect, float ratio, TaskRowStatus status)
    {
        float radius = trackRect.Height * 0.5f;
        Color trackColor = status == TaskRowStatus.Unavailable ? ColorBarTrackUnavailable : ColorBarTrack;
        using (GraphicsPath trackPath = MakeRoundedRect(trackRect, radius))
        using (SolidBrush trackBrush = new SolidBrush(trackColor))
        {
            g.FillPath(trackBrush, trackPath);
            if (status == TaskRowStatus.Unavailable)
            {
                using (Pen outline = new Pen(Color.FromArgb(44, 44, 50), 0.75f))
                {
                    g.DrawPath(outline, trackPath);
                }
                return;
            }
        }

        if (ratio <= 0f)
        {
            return;
        }

        float fillW = Math.Max(trackRect.Height, Math.Min(trackRect.Width, trackRect.Width * ratio));
        RectangleF fillRect = new RectangleF(trackRect.X, trackRect.Y, fillW, trackRect.Height);
        using (GraphicsPath fillPath = MakeRoundedRect(fillRect, radius))
        using (SolidBrush fillBrush = new SolidBrush(status == TaskRowStatus.Partial ? ColorBarFillPartial : ColorBarFillComplete))
        {
            g.FillPath(fillBrush, fillPath);
        }
    }

    BodyHit HitTest(Point pt, Rectangle bodyRect)
    {
        if (!bodyRect.Contains(pt))
        {
            return new BodyHit();
        }

        if (subView == TaskSubView.Detail && detailRow != null)
        {
            Rectangle linkRect = GetDetailRelatedLinkRect(bodyRect, detailRow);
            if (!linkRect.IsEmpty && linkRect.Contains(pt))
            {
                return new BodyHit { Kind = BodyZoneKind.DetailRelatedLink };
            }
            return new BodyHit();
        }

        Rectangle filterRect;
        Rectangle directRect;
        Rectangle delegatedRect;
        Rectangle recentRect;
        Rectangle freshRect;
        Rectangle totalRect;
        ComputeControlStripLayout(bodyRect, out filterRect, out directRect, out delegatedRect, out recentRect, out freshRect, out totalRect);

        if (filterRect.Contains(pt)) return new BodyHit { Kind = BodyZoneKind.FilterDropdown };
        if (directRect.Contains(pt)) return new BodyHit { Kind = BodyZoneKind.ScopeDirect };
        if (delegatedRect.Contains(pt)) return new BodyHit { Kind = BodyZoneKind.ScopeDelegated };
        if (recentRect.Contains(pt)) return new BodyHit { Kind = BodyZoneKind.SortRecent };
        if (freshRect.Contains(pt)) return new BodyHit { Kind = BodyZoneKind.SortFresh };
        if (totalRect.Contains(pt)) return new BodyHit { Kind = BodyZoneKind.SortTotal };

        Rectangle listRect = GetListViewportRect(bodyRect);
        if (!listRect.Contains(pt))
        {
            return new BodyHit();
        }

        if (visibleRows.Count == 0 || (loadState == TaskLoadState.Error && allRows.Count == 0))
        {
            Rectangle btnRect = GetActionButtonRect(listRect);
            if (!btnRect.IsEmpty && btnRect.Contains(pt))
            {
                return new BodyHit { Kind = BodyZoneKind.ActionButton };
            }
            return new BodyHit();
        }

        if (visibleRows.Count > VisibleRowCount && !lastTrackRect.IsEmpty && lastTrackRect.Contains(pt))
        {
            return new BodyHit { Kind = BodyZoneKind.ScrollbarTrack };
        }

        int relY = pt.Y - listRect.Y;
        int visualRow = relY / RowHeight;
        int dataIndex = scrollOffset + visualRow;
        if (visualRow >= 0 && visualRow < VisibleRowCount && dataIndex >= 0 && dataIndex < visibleRows.Count)
        {
            return new BodyHit { Kind = BodyZoneKind.Row, RowIndex = dataIndex };
        }
        return new BodyHit();
    }

    void ComputeControlStripLayout(
        Rectangle bodyRect,
        out Rectangle filterRect,
        out Rectangle directRect,
        out Rectangle delegatedRect,
        out Rectangle recentRect,
        out Rectangle freshRect,
        out Rectangle totalRect)
    {
        int y = bodyRect.Y;
        int h = ControlStripHeight;

        int recentW = 42;
        int freshW = 36;
        int totalW = 34;
        int sortTotalW = recentW + freshW + totalW;
        int sortX = bodyRect.Right - sortTotalW;

        recentRect = new Rectangle(sortX, y, recentW, h);
        freshRect = new Rectangle(sortX + recentW, y, freshW, h);
        totalRect = new Rectangle(sortX + recentW + freshW, y, totalW, h);

        int directW = 38;
        int delegatedW = 56;
        int scopeTotalW = directW + delegatedW;
        int scopeX = sortX - 5 - scopeTotalW;
        directRect = new Rectangle(scopeX, y, directW, h);
        delegatedRect = new Rectangle(scopeX + directW, y, delegatedW, h);

        int maxFilterW = Math.Max(42, scopeX - bodyRect.X - 5);
        string filterLabel = string.IsNullOrEmpty(activeFilter.DisplayLabel) ? "All" : activeFilter.DisplayLabel;
        Size measured = TextRenderer.MeasureText(
            filterLabel,
            activeFilter.Kind == TaskFilterKind.All ? metaFont : metaBoldFont,
            new Size(maxFilterW, h),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        int filterW = Math.Min(maxFilterW, Math.Max(40, measured.Width + 22));
        filterRect = new Rectangle(bodyRect.X, y, filterW, h);
    }

    Rectangle GetFilterRect(Rectangle bodyRect)
    {
        Rectangle filterRect;
        Rectangle d1, d2, s1, s2, s3;
        ComputeControlStripLayout(bodyRect, out filterRect, out d1, out d2, out s1, out s2, out s3);
        return filterRect;
    }

    static Rectangle GetListViewportRect(Rectangle bodyRect)
    {
        int top = bodyRect.Y + ControlStripHeight + 6;
        return new Rectangle(bodyRect.X, top, bodyRect.Width, Math.Max(40, bodyRect.Bottom - top));
    }

    Rectangle GetActionButtonRect(Rectangle listRect)
    {
        string label = loadState == TaskLoadState.Error && allRows.Count == 0 ? "Retry" : GetEmptyActionLabel();
        if (string.IsNullOrEmpty(label))
        {
            return Rectangle.Empty;
        }
        int width = label.Length > 10 ? 128 : 88;
        return new Rectangle(listRect.X, listRect.Y + 86, width, 28);
    }

    string GetEmptyActionLabel()
    {
        if (loadState == TaskLoadState.Error && allRows.Count == 0)
        {
            return "Retry";
        }
        if (allRows.Count == 0)
        {
            return "Refresh";
        }
        if (runScope == TaskRunScope.Direct && delegatedMatchCount > 0)
        {
            return "View delegated";
        }
        if (runScope == TaskRunScope.Delegated && directMatchCount > 0)
        {
            return "View direct";
        }
        if (activeFilter.Kind != TaskFilterKind.All)
        {
            return "Show all tasks";
        }
        return string.Empty;
    }

    Rectangle GetDetailRelatedLinkRect(Rectangle bodyRect, TaskUsageRow row)
    {
        string text = GetDetailRelatedLinkText(row);
        if (string.IsNullOrEmpty(text))
        {
            return Rectangle.Empty;
        }
        Size sz = TextRenderer.MeasureText(text, metaBoldFont, new Size(bodyRect.Width, 18), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        return new Rectangle(bodyRect.X, bodyRect.Y + 148, Math.Min(bodyRect.Width, sz.Width + 6), 18);
    }

    string GetDetailRelatedLinkText(TaskUsageRow row)
    {
        if (row == null)
        {
            return string.Empty;
        }
        if (row.Delegated && !string.IsNullOrEmpty(row.ParentId))
        {
            TaskUsageRow parent = FindRowById(row.ParentId);
            if (parent != null)
            {
                string parentTitle = string.IsNullOrWhiteSpace(parent.Title) ? "parent task" : parent.Title.Trim();
                return "Parent: " + parentTitle;
            }
            return string.Empty;
        }
        if (!row.Delegated)
        {
            int childCount = CountDelegatedChildren(row.Id);
            if (childCount > 0)
            {
                return childCount == 1 ? "View 1 delegated run" : ("View " + childCount.ToString(CultureInfo.InvariantCulture) + " delegated runs");
            }
        }
        return string.Empty;
    }

    string BuildDetailFooterText(TaskUsageRow row)
    {
        if (row == null)
        {
            return string.Empty;
        }
        if (row.Delegated && !string.IsNullOrEmpty(row.ParentId))
        {
            return "Delegated run · Parent " + row.ParentId.Trim();
        }
        if (!string.IsNullOrWhiteSpace(row.InstanceId))
        {
            return "Account · " + FormatAccountLabel(NormalizeProviderName(row.Provider), row.InstanceId.Trim());
        }
        if (!string.IsNullOrWhiteSpace(row.Id))
        {
            return "Run " + row.Id.Trim();
        }
        return string.Empty;
    }

    void RebuildFilteredRows(bool keepSelection)
    {
        visibleRows.Clear();
        directMatchCount = 0;
        delegatedMatchCount = 0;

        for (int i = 0; i < allRows.Count; i++)
        {
            TaskUsageRow row = allRows[i];
            if (!activeFilter.Matches(row))
            {
                continue;
            }
            if (row.Delegated)
            {
                delegatedMatchCount++;
            }
            else
            {
                directMatchCount++;
            }

            bool matchesScope = (runScope == TaskRunScope.Delegated) == row.Delegated;
            if (matchesScope)
            {
                visibleRows.Add(row);
            }
        }

        visibleRows.Sort(delegate(TaskUsageRow a, TaskUsageRow b)
        {
            return CompareRows(a, b, sortMode);
        });

        currentComparisonMax = ComputeComparisonMax(visibleRows, sortMode);

        selectedVisibleIndex = -1;
        if (keepSelection && !string.IsNullOrEmpty(selectedRowId))
        {
            for (int i = 0; i < visibleRows.Count; i++)
            {
                if (string.Equals(visibleRows[i].Id, selectedRowId, StringComparison.OrdinalIgnoreCase))
                {
                    selectedVisibleIndex = i;
                    break;
                }
            }
        }
        if (selectedVisibleIndex < 0 && visibleRows.Count > 0)
        {
            selectedVisibleIndex = 0;
            selectedRowId = visibleRows[0].Id;
        }
        else if (visibleRows.Count == 0)
        {
            selectedRowId = null;
        }

        ClampScrollOffset();
    }

    bool SetScrollOffset(int nextOffset)
    {
        int maxOffset = Math.Max(0, visibleRows.Count - VisibleRowCount);
        int clamped = Math.Max(0, Math.Min(maxOffset, nextOffset));
        if (clamped == scrollOffset)
        {
            return false;
        }
        scrollOffset = clamped;
        NotifyInvalidate();
        return true;
    }

    void ClampScrollOffset()
    {
        int maxOffset = Math.Max(0, visibleRows.Count - VisibleRowCount);
        if (scrollOffset > maxOffset)
        {
            scrollOffset = maxOffset;
        }
        if (scrollOffset < 0)
        {
            scrollOffset = 0;
        }
    }

    void UpdateScrollFromDragY(int mouseY)
    {
        int maxOffset = Math.Max(0, visibleRows.Count - VisibleRowCount);
        if (maxOffset <= 0 || lastTrackRect.IsEmpty)
        {
            return;
        }
        int trackTop = lastTrackRect.Y;
        int travel = Math.Max(1, lastTrackRect.Height - lastThumbRect.Height);
        int thumbTop = Math.Max(trackTop, Math.Min(trackTop + travel, mouseY - scrollbarDragGrabOffset));
        float fraction = (float)(thumbTop - trackTop) / (float)travel;
        int nextOffset = (int)Math.Round(fraction * maxOffset);
        SetScrollOffset(nextOffset);
    }

    void JumpScrollToTrackY(int mouseY)
    {
        int maxOffset = Math.Max(0, visibleRows.Count - VisibleRowCount);
        if (maxOffset <= 0 || lastTrackRect.IsEmpty)
        {
            return;
        }
        float fraction = (float)(mouseY - lastTrackRect.Y) / (float)Math.Max(1, lastTrackRect.Height);
        fraction = Math.Max(0f, Math.Min(1f, fraction));
        SetScrollOffset((int)Math.Round(fraction * maxOffset));
        Rectangle listRect = GetListViewportRect(lastBodyRect);
        int trackH = VisibleRowCount * RowHeight - 4;
        float visibleFraction = (float)VisibleRowCount / (float)visibleRows.Count;
        int thumbH = Math.Max(18, (int)Math.Round(trackH * visibleFraction));
        int travel = Math.Max(1, trackH - thumbH);
        int thumbY = listRect.Y + 2 + (int)Math.Round(travel * ((float)scrollOffset / (float)maxOffset));
        lastThumbRect = new Rectangle(lastTrackRect.X, thumbY, lastTrackRect.Width, thumbH);
    }

    void UpdateHoverToolTip(BodyHit hit, bool filterMenuOpen)
    {
        if (filterMenuOpen)
        {
            NotifyToolTip(string.Empty);
            return;
        }
        if (hit.Kind == BodyZoneKind.FilterDropdown)
        {
            NotifyToolTip("Filter by provider or account");
        }
        else if (hit.Kind == BodyZoneKind.ScopeDirect)
        {
            NotifyToolTip("Direct tasks (" + directMatchCount.ToString(CultureInfo.InvariantCulture) + ")");
        }
        else if (hit.Kind == BodyZoneKind.ScopeDelegated)
        {
            NotifyToolTip("Delegated runs kept separate (" + delegatedMatchCount.ToString(CultureInfo.InvariantCulture) + ")");
        }
        else if (hit.Kind == BodyZoneKind.SortRecent)
        {
            NotifyToolTip("Rank by most recent completion");
        }
        else if (hit.Kind == BodyZoneKind.SortFresh)
        {
            NotifyToolTip("Rank by fresh tokens (noncached input + output)");
        }
        else if (hit.Kind == BodyZoneKind.SortTotal)
        {
            NotifyToolTip("Rank by total tokens (input + output)");
        }
        else if (hit.Kind == BodyZoneKind.Row && hit.RowIndex >= 0 && hit.RowIndex < visibleRows.Count)
        {
            TaskUsageRow row = visibleRows[hit.RowIndex];
            TaskRowStatus st = ParseRowStatus(row.Status);
            string tip = st == TaskRowStatus.Unavailable
                ? "Click for details (token usage unavailable)"
                : "Click for full counts and model (bars compare within this list)";
            NotifyToolTip(tip);
        }
        else if (hit.Kind == BodyZoneKind.DetailRelatedLink)
        {
            NotifyToolTip(detailRow != null && detailRow.Delegated ? "Open parent task details" : "Switch to delegated runs");
        }
        else
        {
            NotifyToolTip(string.Empty);
        }
    }

    TaskUsageRow FindRowById(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }
        string target = id.Trim();
        for (int i = 0; i < allRows.Count; i++)
        {
            if (string.Equals(allRows[i].Id, target, StringComparison.OrdinalIgnoreCase))
            {
                return allRows[i];
            }
        }
        return null;
    }

    int CountDelegatedChildren(string parentId)
    {
        if (string.IsNullOrWhiteSpace(parentId))
        {
            return 0;
        }
        string target = parentId.Trim();
        int count = 0;
        for (int i = 0; i < allRows.Count; i++)
        {
            if (allRows[i].Delegated && string.Equals(allRows[i].ParentId, target, StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }
        return count;
    }

    string FormatAccountLabel(string provider, string instanceId)
    {
        Func<string, string> resolver = ResolveAccountNameFn;
        if (resolver != null)
        {
            string resolved = resolver(instanceId);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved.Trim();
            }
        }
        string shortInst = ShortId(instanceId);
        if (!string.IsNullOrEmpty(provider))
        {
            return provider + " · " + shortInst;
        }
        return shortInst;
    }

    DateTime GetUtcNow()
    {
        Func<DateTime> fn = UtcNowFn;
        return fn != null ? fn() : DateTime.UtcNow;
    }

    void NotifyInvalidate()
    {
        Action fn = RequestInvalidateFn;
        if (fn != null)
        {
            fn();
        }
    }

    void NotifyToolTip(string text)
    {
        Action<string> fn = UpdateToolTipFn;
        if (fn != null)
        {
            fn(text);
        }
    }

    internal static TaskRowStatus ParseRowStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return TaskRowStatus.Unavailable;
        }
        string trimmed = status.Trim();
        if (string.Equals(trimmed, "complete", StringComparison.OrdinalIgnoreCase))
        {
            return TaskRowStatus.Complete;
        }
        if (string.Equals(trimmed, "partial", StringComparison.OrdinalIgnoreCase))
        {
            return TaskRowStatus.Partial;
        }
        return TaskRowStatus.Unavailable;
    }

    internal static int CompareRows(TaskUsageRow a, TaskUsageRow b, TaskSortMode mode)
    {
        if (object.ReferenceEquals(a, b)) return 0;
        if (a == null) return 1;
        if (b == null) return -1;

        if (mode == TaskSortMode.Recent)
        {
            int cmpTime = NormalizeUtc(b.CompletedUtc).CompareTo(NormalizeUtc(a.CompletedUtc));
            if (cmpTime != 0) return cmpTime;

            int cmpFresh = Math.Max(0L, b.Fresh).CompareTo(Math.Max(0L, a.Fresh));
            if (cmpFresh != 0) return cmpFresh;
        }
        else
        {
            bool aAvail = ParseRowStatus(a.Status) != TaskRowStatus.Unavailable;
            bool bAvail = ParseRowStatus(b.Status) != TaskRowStatus.Unavailable;
            if (aAvail != bAvail)
            {
                return aAvail ? -1 : 1;
            }

            if (mode == TaskSortMode.Fresh)
            {
                int cmpFresh = Math.Max(0L, b.Fresh).CompareTo(Math.Max(0L, a.Fresh));
                if (cmpFresh != 0) return cmpFresh;

                int cmpTotal = Math.Max(0L, b.Total).CompareTo(Math.Max(0L, a.Total));
                if (cmpTotal != 0) return cmpTotal;
            }
            else
            {
                int cmpTotal = Math.Max(0L, b.Total).CompareTo(Math.Max(0L, a.Total));
                if (cmpTotal != 0) return cmpTotal;

                int cmpFresh = Math.Max(0L, b.Fresh).CompareTo(Math.Max(0L, a.Fresh));
                if (cmpFresh != 0) return cmpFresh;
            }

            int cmpTime = NormalizeUtc(b.CompletedUtc).CompareTo(NormalizeUtc(a.CompletedUtc));
            if (cmpTime != 0) return cmpTime;
        }

        return string.Compare(a.Id ?? string.Empty, b.Id ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    internal static long ComputeComparisonMax(IList<TaskUsageRow> rows, TaskSortMode mode)
    {
        long maxVal = 0L;
        if (rows == null)
        {
            return 0L;
        }
        for (int i = 0; i < rows.Count; i++)
        {
            TaskUsageRow row = rows[i];
            if (row == null || ParseRowStatus(row.Status) == TaskRowStatus.Unavailable)
            {
                continue;
            }
            long val = mode == TaskSortMode.Total ? Math.Max(0L, row.Total) : Math.Max(0L, row.Fresh);
            if (val > maxVal)
            {
                maxVal = val;
            }
        }
        return maxVal;
    }

    internal static float ComputeRelativeBarRatio(TaskUsageRow row, long maxMetric, TaskSortMode mode)
    {
        if (row == null || maxMetric <= 0L || ParseRowStatus(row.Status) == TaskRowStatus.Unavailable)
        {
            return 0f;
        }
        long val = mode == TaskSortMode.Total ? Math.Max(0L, row.Total) : Math.Max(0L, row.Fresh);
        if (val <= 0L)
        {
            return 0f;
        }
        float ratio = (float)val / (float)maxMetric;
        if (ratio < 0.03f) return 0.03f;
        if (ratio > 1f) return 1f;
        return ratio;
    }

    internal static string FormatRowMetric(TaskUsageRow row, TaskRowStatus status, TaskSortMode mode)
    {
        if (status == TaskRowStatus.Unavailable)
        {
            return "Unavailable";
        }
        if (mode == TaskSortMode.Total)
        {
            return FormatCompactTokens(row.Total) + " total";
        }
        return FormatCompactTokens(row.Fresh) + " fresh";
    }

    internal static string FormatCompactTokens(long count)
    {
        long safe = Math.Max(0L, count);
        if (safe < 1000L)
        {
            return safe.ToString(CultureInfo.InvariantCulture);
        }
        if (safe < 100000L)
        {
            return (safe / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k";
        }
        if (safe < 1000000L)
        {
            return (safe / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "k";
        }
        return (safe / 1000000.0).ToString("0.##", CultureInfo.InvariantCulture) + "M";
    }

    internal static string FormatExactTokens(long count)
    {
        return Math.Max(0L, count).ToString("N0", CultureInfo.InvariantCulture);
    }

    internal static string FormatRelativeTime(DateTime completedUtc, DateTime nowUtc)
    {
        if (completedUtc == DateTime.MinValue)
        {
            return "Time unknown";
        }
        DateTime utc = NormalizeUtc(completedUtc);
        DateTime refUtc = NormalizeUtc(nowUtc);
        TimeSpan age = refUtc - utc;
        if (age.TotalSeconds < 0)
        {
            age = TimeSpan.Zero;
        }
        if (age.TotalSeconds < 60)
        {
            return "just now";
        }
        if (age.TotalMinutes < 60)
        {
            return ((int)age.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m ago";
        }
        if (age.TotalHours < 24)
        {
            return ((int)age.TotalHours).ToString(CultureInfo.InvariantCulture) + "h ago";
        }
        if (age.TotalDays < 7)
        {
            return ((int)age.TotalDays).ToString(CultureInfo.InvariantCulture) + "d ago";
        }
        return utc.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture);
    }

    internal static string FormatDetailTimestamp(DateTime completedUtc, DateTime nowUtc)
    {
        if (completedUtc == DateTime.MinValue)
        {
            return "Completion time unknown";
        }
        DateTime utc = NormalizeUtc(completedUtc);
        DateTime local = utc.ToLocalTime();
        return FormatRelativeTime(utc, nowUtc) + " (" + local.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture) + ")";
    }

    static DateTime NormalizeUtc(DateTime dt)
    {
        if (dt == DateTime.MinValue) return dt;
        if (dt.Kind == DateTimeKind.Utc) return dt;
        if (dt.Kind == DateTimeKind.Local) return dt.ToUniversalTime();
        return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
    }

    static string NormalizeProviderName(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            return string.Empty;
        }
        string trimmed = provider.Trim();
        for (int i = 0; i < CanonicalProviders.Length; i++)
        {
            if (string.Equals(CanonicalProviders[i], trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return CanonicalProviders[i];
            }
        }
        return trimmed;
    }

    static int CompareProviderNames(string a, string b)
    {
        int ia = Array.IndexOf(CanonicalProviders, a);
        int ib = Array.IndexOf(CanonicalProviders, b);
        if (ia >= 0 && ib >= 0) return ia.CompareTo(ib);
        if (ia >= 0) return -1;
        if (ib >= 0) return 1;
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    static string ShortId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return string.Empty;
        }
        string trimmed = id.Trim();
        if (trimmed.Length <= 8)
        {
            return trimmed;
        }
        return trimmed.Substring(0, 8);
    }

    static string NormalizeWhitespace(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }
        string[] parts = raw.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", parts);
    }

    static void DrawPillShell(Graphics g, Rectangle rect, float radius, Color fillColor, Color borderColor, bool drawFocus)
    {
        using (GraphicsPath path = MakeRoundedRect(rect, radius))
        {
            using (SolidBrush fill = new SolidBrush(fillColor))
            {
                g.FillPath(fill, path);
            }
            using (Pen pen = new Pen(drawFocus ? ColorFocusRing : borderColor, 1f))
            {
                g.DrawPath(pen, path);
            }
        }
    }

    static GraphicsPath MakeRoundedRect(RectangleF r, float radius)
    {
        GraphicsPath path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.Left, r.Top, d, d, 180f, 90f);
        path.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }
}
