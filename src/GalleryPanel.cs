using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Karina
{
    // One ListBox item per file keeps native Ctrl/Shift selection and keyboard focus.
    // Only the rows intersecting the viewport need WPF containers.
    public sealed class GalleryPanel : VirtualizingPanel, IScrollInfo
    {
        const double PreferredWidth = 144, RowHeight = 134;
        int columns = 1, first, end;
        internal Action ViewportChanged;
        internal int First { get { return first; } }
        internal int Count { get { return end - first; } }

        public ScrollViewer ScrollOwner { get; set; }
        public bool CanVerticallyScroll { get; set; }
        public bool CanHorizontallyScroll { get; set; }
        public double ExtentWidth { get { return ViewportWidth; } }
        public double ExtentHeight { get; private set; }
        public double ViewportWidth { get; private set; }
        public double ViewportHeight { get; private set; }
        public double VerticalOffset { get; private set; }
        public double HorizontalOffset { get { return 0; } }

        protected override Size MeasureOverride(Size available)
        {
            var owner = ItemsControl.GetItemsOwner(this);
            int total = owner.Items.Count;
            double width = double.IsInfinity(available.Width) ? PreferredWidth : available.Width;
            int across = Math.Max(1, (int)Math.Round(width / PreferredWidth));
            double extent = Math.Ceiling((double)total / across) * RowHeight;
            double height = double.IsInfinity(available.Height) ? extent : available.Height;
            double offset = VerticalOffset;
            if (columns != across)
            {
                // Keep the first visible file in view when the number of columns changes.
                offset = first / across * RowHeight;
                columns = across;
            }
            offset = Math.Max(0, Math.Min(offset, extent - height));
            bool resized = width != ViewportWidth || height != ViewportHeight || extent != ExtentHeight || offset != VerticalOffset;
            ViewportWidth = width;
            ViewportHeight = height;
            ExtentHeight = extent;
            VerticalOffset = offset;
            if (resized && ScrollOwner != null) ScrollOwner.InvalidateScrollInfo();

            int start = (int)(offset / RowHeight) * columns;
            int stop = Math.Min(total, (int)Math.Ceiling((offset + height) / RowHeight) * columns);
            bool changed = first != start || end != stop;
            first = start;
            end = stop;
            var children = InternalChildren;
            var generator = ItemContainerGenerator;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                var position = new GeneratorPosition(i, 0);
                int index = generator.IndexFromGeneratorPosition(position);
                if (index >= first && index < end) continue;
                generator.Remove(position, 1);
                RemoveInternalChildRange(i, 1);
            }
            if (end > first)
            {
                var begin = generator.GeneratorPositionFromIndex(first);
                using (generator.StartAt(begin, GeneratorDirection.Forward, true))
                {
                    for (int index = first; index < end; index++)
                    {
                        bool created;
                        var child = (UIElement)generator.GenerateNext(out created);
                        if (created)
                        {
                            InsertInternalChild(index - first, child);
                            generator.PrepareItemContainer(child);
                        }
                        child.Measure(new Size(width / columns, RowHeight));
                    }
                }
            }
            if (changed && ViewportChanged != null) ViewportChanged();
            return new Size(width, height);
        }

        protected override Size ArrangeOverride(Size size)
        {
            double width = size.Width / columns;
            for (int i = 0; i < InternalChildren.Count; i++)
            {
                int index = first + i;
                InternalChildren[i].Arrange(new Rect(index % columns * width, index / columns * RowHeight - VerticalOffset, width, RowHeight));
            }
            return size;
        }

        protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
        {
            base.OnItemsChanged(sender, args);
            if (args.Action == NotifyCollectionChangedAction.Reset)
                VerticalOffset = 0;
            else if (args.ItemUICount > 0)
                RemoveInternalChildRange(args.Action == NotifyCollectionChangedAction.Move ? args.OldPosition.Index : args.Position.Index, args.ItemUICount);
            InvalidateMeasure();
        }

        protected override void BringIndexIntoView(int index)
        {
            double top = index / columns * RowHeight;
            if (top < VerticalOffset) SetVerticalOffset(top);
            else if (top + RowHeight > VerticalOffset + ViewportHeight)
                SetVerticalOffset(top + RowHeight - ViewportHeight);
        }

        public Rect MakeVisible(Visual visual, Rect rectangle)
        {
            if (visual == null || !IsAncestorOf(visual) || rectangle.IsEmpty) return Rect.Empty;
            var bounds = visual.TransformToAncestor(this).TransformBounds(rectangle);
            double previous = VerticalOffset;
            if (bounds.Top < 0) SetVerticalOffset(previous + bounds.Top);
            else if (bounds.Bottom > ViewportHeight) SetVerticalOffset(previous + bounds.Bottom - ViewportHeight);
            bounds.Offset(0, previous - VerticalOffset);
            return bounds;
        }

        public void SetVerticalOffset(double value)
        {
            double offset = Math.Max(0, Math.Min(value, ExtentHeight - ViewportHeight));
            if (offset == VerticalOffset) return;
            VerticalOffset = offset;
            InvalidateMeasure();
            if (ScrollOwner != null) ScrollOwner.InvalidateScrollInfo();
        }

        public void LineUp() { SetVerticalOffset(VerticalOffset - RowHeight / 3); }
        public void LineDown() { SetVerticalOffset(VerticalOffset + RowHeight / 3); }
        public void MouseWheelUp() { SetVerticalOffset(VerticalOffset - RowHeight); }
        public void MouseWheelDown() { SetVerticalOffset(VerticalOffset + RowHeight); }
        public void PageUp() { SetVerticalOffset(VerticalOffset - ViewportHeight); }
        public void PageDown() { SetVerticalOffset(VerticalOffset + ViewportHeight); }
        public void LineLeft() { }
        public void LineRight() { }
        public void PageLeft() { }
        public void PageRight() { }
        public void MouseWheelLeft() { }
        public void MouseWheelRight() { }
        public void SetHorizontalOffset(double value) { }
    }
}
