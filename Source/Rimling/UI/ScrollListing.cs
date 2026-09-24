using UnityEngine;
using Verse;

namespace Rimling.UI
{
    // A vertical Listing_Standard inside a scroll view that remembers its content height.
    public sealed class ScrollListing
    {
        public Vector2 Position;
        float contentHeight = 600f;
        Listing_Standard listing;

        public Listing_Standard Begin(Rect outRect)
        {
            float w = outRect.width - 16f;
            var view = new Rect(0f, 0f, w, Mathf.Max(contentHeight, outRect.height - 2f));
            Widgets.BeginScrollView(outRect, ref Position, view);
            listing = new Listing_Standard { maxOneColumn = true };
            listing.Begin(view);
            return listing;
        }

        public void End()
        {
            if (listing == null) return;
            contentHeight = listing.CurHeight + 16f;
            listing.End();
            Widgets.EndScrollView();
            listing = null;
        }

        public void ScrollToTop() { Position = Vector2.zero; }
    }
}
