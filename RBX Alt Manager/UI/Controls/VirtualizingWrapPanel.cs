using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Lays a list's items out as a grid of equal cells that wraps to the width it is given, and only creates the cells
    /// that are on screen (plus a row either side), so a list of hundreds of cards costs about as much as one screenful.
    /// A cell that scrolls out of view is kept and handed the next item that scrolls in, instead of a new one being built:
    /// building a card (its template and everything in it) is most of what scrolling costs.
    ///
    /// It does not scroll itself: it asks for the height of every row, and the ScrollViewer around it scrolls by pixel
    /// (ScrollViewer.CanContentScroll="False"). It finds out which rows are showing from where it sits inside that
    /// ScrollViewer, so it also works as the panel inside each group of a grouped list.
    /// </summary>
    public sealed class VirtualizingWrapPanel : VirtualizingPanel
    {
        /// <summary>The narrowest a cell may be. Cells share the full width equally, so they are usually a little wider.</summary>
        public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(nameof(ItemWidth), typeof(double), typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(120d, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(nameof(ItemHeight), typeof(double), typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(120d, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public double ItemWidth { get => (double)GetValue(ItemWidthProperty); set => SetValue(ItemWidthProperty, value); }
        public double ItemHeight { get => (double)GetValue(ItemHeightProperty); set => SetValue(ItemHeightProperty, value); }

        private int Columns = 1;
        private int FirstShown, LastShown = -1; // the items that have a cell right now; none while Last is below First
        private bool Placed;                    // arranged at least once, so its position on screen is known
        private bool Watching;

        public VirtualizingWrapPanel()
        {
            Unloaded += (s, e) => Watch(false);
        }

        // Scrolling moves this panel without measuring it again, so after every layout pass it checks whether other rows have come into view.
        // It starts watching when it is first measured: by the time Loaded is raised, the layout pass that placed it is already over.
        private void Watch(bool On)
        {
            if (On == Watching) return;

            Watching = On;

            if (On) LayoutUpdated += OnLayoutUpdated;
            else LayoutUpdated -= OnLayoutUpdated;
        }

        private void OnLayoutUpdated(object sender, EventArgs e)
        {
            if (PresentationSource.FromVisual(this) == null) { Watch(false); return; } // thrown away with its group

            if (!IsVisible || !Placed) return;

            Range(ItemCount, out int First, out int Last);

            if (First != FirstShown || Last != LastShown) InvalidateMeasure();
        }

        private int ItemCount => (ItemContainerGenerator as ItemContainerGenerator)?.Items?.Count ?? 0;

        private double RowHeight => Math.Max(1, ItemHeight);

        /// <summary>The first and last item that should have a cell: every row on screen and one more above and below.</summary>
        private void Range(int Count, out int First, out int Last)
        {
            First = 0;
            Last = -1;

            if (Count == 0 || !Placed) return; // where it sits is not known before the first arrange; the pass after it fills the cells in

            ScrollViewer Host = null;

            for (DependencyObject Up = VisualTreeHelper.GetParent(this); Up != null && Host == null; Up = VisualTreeHelper.GetParent(Up))
                Host = Up as ScrollViewer;

            double Top = 0, Bottom = SystemParameters.PrimaryScreenHeight; // not inside a ScrollViewer: a screenful

            if (Host != null)
            {
                Top = -TransformToAncestor(Host).Transform(new Point()).Y;
                Bottom = Top + Host.ActualHeight;
            }

            int Rows = (Count + Columns - 1) / Columns;
            int FirstRow = (int)Math.Floor(Top / RowHeight) - 1, LastRow = (int)Math.Floor(Bottom / RowHeight) + 1;

            if (LastRow < 0 || FirstRow >= Rows) return; // scrolled out of view altogether

            First = Math.Max(0, FirstRow) * Columns;
            Last = Math.Min(Count, (Math.Min(Rows - 1, LastRow) + 1) * Columns) - 1;
        }

        protected override Size MeasureOverride(Size Available)
        {
            UIElementCollection Cells = InternalChildren; // reading this first is what connects the panel to the list's generator
            IItemContainerGenerator Generator = ItemContainerGenerator;

            Watch(true);

            int Count = ItemCount;
            double MinWidth = Math.Max(1, ItemWidth);
            double Width = double.IsInfinity(Available.Width) ? MinWidth * Math.Max(1, Math.Min(Count, 4)) : Available.Width;

            Columns = Math.Max(1, (int)Math.Floor((Width + 0.5) / MinWidth));

            int Rows = (Count + Columns - 1) / Columns;
            Size Whole = new Size(Width, Rows * RowHeight);

            if (Generator == null) return Whole;

            Range(Count, out int First, out int Last);

            // Cells that have left the view go first, so the ones that stay are one unbroken run. They are given back to the
            // generator to be used again for the items coming into view below.
            IRecyclingItemContainerGenerator Recycler = Generator as IRecyclingItemContainerGenerator;

            for (int i = Cells.Count - 1; i >= 0; i--)
            {
                GeneratorPosition Position = new GeneratorPosition(i, 0);
                int Index = Generator.IndexFromGeneratorPosition(Position);

                if (Index >= First && Index <= Last) continue;

                // Not one with keyboard focus or the mouse held down on it: reused straight away for another account, Enter or
                // letting go would act on that account instead. Such a cell is let go of as before.
                if (Recycler != null && !Cells[i].IsKeyboardFocusWithin && !Cells[i].IsMouseCaptureWithin) Recycler.Recycle(Position, 1);
                else Generator.Remove(Position, 1);

                RemoveInternalChildRange(i, 1);
            }

            if (Last >= First)
            {
                Size Cell = new Size(Width / Columns, RowHeight);
                GeneratorPosition Start = Generator.GeneratorPositionFromIndex(First);
                int At = Start.Offset == 0 ? Start.Index : Start.Index + 1;

                using (Generator.StartAt(Start, GeneratorDirection.Forward, true))
                    for (int Index = First; Index <= Last; Index++, At++)
                    {
                        if (!(Generator.GenerateNext(out bool Fresh) is UIElement Made)) break;

                        // New, or one given back above (it was taken out of the panel then): either way it goes in at its place
                        // and is prepared for its item. One that already had this item stays as it is.
                        if (Fresh || VisualTreeHelper.GetParent(Made) != this)
                        {
                            if (At >= Cells.Count) AddInternalChild(Made);
                            else InsertInternalChild(At, Made);

                            Generator.PrepareItemContainer(Made);
                        }

                        Made.Measure(Cell);
                    }
            }

            FirstShown = First;
            LastShown = Last;

            return Whole;
        }

        protected override Size ArrangeOverride(Size Final)
        {
            UIElementCollection Cells = InternalChildren;
            IItemContainerGenerator Generator = ItemContainerGenerator;

            double Width = Final.Width / Columns;

            for (int i = 0; Generator != null && i < Cells.Count; i++)
            {
                int Index = Generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));

                if (Index >= 0) Cells[i].Arrange(new Rect((Index % Columns) * Width, (Index / Columns) * RowHeight, Width, RowHeight));
            }

            Placed = true;

            return Final;
        }

        // Adding needs nothing here (the next measure makes the cell); a reset is cleared by the base class.
        protected override void OnItemsChanged(object sender, ItemsChangedEventArgs Args)
        {
            switch (Args.Action)
            {
                case System.Collections.Specialized.NotifyCollectionChangedAction.Remove:
                case System.Collections.Specialized.NotifyCollectionChangedAction.Replace:
                case System.Collections.Specialized.NotifyCollectionChangedAction.Move:
                    if (Args.ItemUICount > 0) RemoveInternalChildRange(Args.Position.Index, Args.ItemUICount);
                    break;
            }
        }

        // Asked for by the keyboard and ScrollIntoView when the item has no cell yet: scroll to where its cell will be.
        protected override void BringIndexIntoView(int Index)
        {
            if (Index < 0 || Index >= ItemCount) return;

            double Width = ActualWidth / Columns;

            BringIntoView(new Rect((Index % Columns) * Width, (Index / Columns) * RowHeight, Width, RowHeight));
        }
    }
}
