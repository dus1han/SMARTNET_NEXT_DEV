"use client";

import { Filter } from "lucide-react";
import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { cn } from "@/lib/cn";

/**
 * A filter on one column, owned by the screen. The table only draws it: a funnel in the header that
 * opens the screen's editor, and a chip above the table while it is set.
 *
 * Filters on different columns apply together. The screen decides what "set" means and sends the
 * whole set to the server — a list that pages on the server can only be filtered there.
 */
export interface ColumnFilter {
  /** True while the filter narrows the list: the funnel is highlighted and a chip is shown. */
  active: boolean;

  /** What the chip says while active, e.g. "Date: 1 Jan – 31 Mar 2026". */
  summary?: string;

  /** The editor inside the popover. `close` dismisses it, for an editor that applies on a button. */
  render: (close: () => void) => ReactNode;

  /** Removes this filter — the chip's ×. */
  onClear: () => void;
}

/** The funnel button and its popover, for one column header. */
export function ColumnFilterButton({ label, filter }: { label: string; filter: ColumnFilter }) {
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  const panel = useRef<HTMLDivElement>(null);
  const [position, setPosition] = useState<{ top: number; left: number } | null>(null);

  // The table scrolls sideways inside an overflow box, which would clip a popover drawn in the header.
  // So it is portalled to the body and placed against the button, kept on screen at the right edge.
  useLayoutEffect(() => {
    if (!open || !button.current) return;
    const rect = button.current.getBoundingClientRect();
    const width = panel.current?.offsetWidth ?? 288;
    setPosition({
      top: rect.bottom + 6,
      left: Math.max(8, Math.min(rect.left, window.innerWidth - width - 8)),
    });
  }, [open]);

  useEffect(() => {
    if (!open) return;

    const onPointer = (e: PointerEvent) => {
      const target = e.target as Node;
      if (panel.current?.contains(target) || button.current?.contains(target)) return;
      setOpen(false);
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        setOpen(false);
        button.current?.focus();
      }
    };
    // A page scroll would leave the popover floating away from its column; closing is the honest answer.
    const onScroll = (e: Event) => {
      if (panel.current?.contains(e.target as Node)) return;
      setOpen(false);
    };

    document.addEventListener("pointerdown", onPointer);
    document.addEventListener("keydown", onKey);
    window.addEventListener("scroll", onScroll, true);
    window.addEventListener("resize", onScroll);
    return () => {
      document.removeEventListener("pointerdown", onPointer);
      document.removeEventListener("keydown", onKey);
      window.removeEventListener("scroll", onScroll, true);
      window.removeEventListener("resize", onScroll);
    };
  }, [open]);

  return (
    <>
      <button
        ref={button}
        type="button"
        aria-label={`Filter ${label}`}
        aria-expanded={open}
        aria-haspopup="dialog"
        onClick={(e) => {
          e.stopPropagation();
          setOpen((current) => !current);
        }}
        className={cn(
          "grid size-6 place-items-center rounded transition-colors duration-150",
          filter.active
            ? "bg-primary/15 text-primary hover:bg-primary/25"
            : "text-muted/70 hover:bg-surface hover:text-text",
        )}
      >
        <Filter className={cn("size-3.5", filter.active && "fill-current")} aria-hidden />
      </button>

      {open &&
        createPortal(
          <div
            ref={panel}
            role="dialog"
            aria-label={`Filter ${label}`}
            style={{ top: position?.top ?? -9999, left: position?.left ?? -9999 }}
            className={cn(
              "fixed z-50 w-72 rounded-lg border border-subtle bg-surface p-3 shadow-lg",
              "animate-in fade-in-0 zoom-in-95 duration-150",
              "text-left text-sm font-normal normal-case tracking-normal text-text",
            )}
          >
            {filter.render(() => setOpen(false))}
          </div>,
          document.body,
        )}
    </>
  );
}
