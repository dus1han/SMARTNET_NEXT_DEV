"use client";

import { Search } from "lucide-react";
import { useState } from "react";
import { cn } from "@/lib/cn";
import { Button } from "@/components/ui";

/**
 * The editors that go inside a column filter's popover. Ticking a box applies at once; a typed range
 * applies on its button, so a half-typed date or amount never sends a request.
 */

const field = cn(
  "w-full rounded-md border border-subtle bg-surface px-2.5 py-1.5 text-sm text-text",
  "focus-visible:border-strong focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/25",
);

const iso = (d: Date) =>
  `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;

/** The common ranges, worked out in the browser's own calendar. */
function presets(): { label: string; from: string; to: string }[] {
  const now = new Date();
  const y = now.getFullYear();
  const m = now.getMonth();
  const q = Math.floor(m / 3) * 3;

  return [
    { label: "This month", from: iso(new Date(y, m, 1)), to: iso(new Date(y, m + 1, 0)) },
    { label: "Last month", from: iso(new Date(y, m - 1, 1)), to: iso(new Date(y, m, 0)) },
    { label: "This quarter", from: iso(new Date(y, q, 1)), to: iso(new Date(y, q + 3, 0)) },
    { label: "This year", from: iso(new Date(y, 0, 1)), to: iso(new Date(y, 11, 31)) },
    { label: "Last year", from: iso(new Date(y - 1, 0, 1)), to: iso(new Date(y - 1, 11, 31)) },
  ];
}

export function DateRangeEditor({
  from,
  to,
  onApply,
  close,
}: {
  from?: string;
  to?: string;
  onApply: (from?: string, to?: string) => void;
  close: () => void;
}) {
  const [start, setStart] = useState(from ?? "");
  const [end, setEnd] = useState(to ?? "");

  const apply = (f?: string, t?: string) => {
    onApply(f || undefined, t || undefined);
    close();
  };

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap gap-1.5">
        {presets().map((p) => (
          <button
            key={p.label}
            type="button"
            onClick={() => apply(p.from, p.to)}
            className={cn(
              "rounded-full border px-2.5 py-1 text-xs transition-colors",
              from === p.from && to === p.to
                ? "border-primary bg-primary/10 text-primary"
                : "border-subtle text-muted hover:text-text",
            )}
          >
            {p.label}
          </button>
        ))}
      </div>

      <div className="grid grid-cols-2 gap-2">
        <label className="space-y-1 text-xs text-muted">
          From
          <input type="date" className={field} value={start} max={end || undefined} onChange={(e) => setStart(e.target.value)} />
        </label>
        <label className="space-y-1 text-xs text-muted">
          To
          <input type="date" className={field} value={end} min={start || undefined} onChange={(e) => setEnd(e.target.value)} />
        </label>
      </div>

      <EditorActions onClear={() => apply()} onApply={() => apply(start, end)} />
    </div>
  );
}

export function NumberRangeEditor({
  min,
  max,
  onApply,
  close,
}: {
  min?: number;
  max?: number;
  onApply: (min?: number, max?: number) => void;
  close: () => void;
}) {
  const [low, setLow] = useState(min?.toString() ?? "");
  const [high, setHigh] = useState(max?.toString() ?? "");
  const parse = (v: string) => (v.trim() === "" || Number.isNaN(Number(v)) ? undefined : Number(v));
  const decimal = /^\d*\.?\d*$/;

  const apply = (a?: number, b?: number) => {
    onApply(a, b);
    close();
  };

  return (
    <form
      className="space-y-3"
      onSubmit={(e) => {
        e.preventDefault();
        apply(parse(low), parse(high));
      }}
    >
      <div className="grid grid-cols-2 gap-2">
        <label className="space-y-1 text-xs text-muted">
          At least
          <input inputMode="decimal" className={field} value={low} onChange={(e) => decimal.test(e.target.value) && setLow(e.target.value)} />
        </label>
        <label className="space-y-1 text-xs text-muted">
          At most
          <input inputMode="decimal" className={field} value={high} onChange={(e) => decimal.test(e.target.value) && setHigh(e.target.value)} />
        </label>
      </div>

      <EditorActions onClear={() => apply()} submit />
    </form>
  );
}

/**
 * A list of options to tick — any number of them, as alternatives. With `searchable`, a box filters the
 * options, and the ticked ones stay at the top so they can always be unticked.
 */
export function CheckListEditor<V extends string>({
  options,
  selected,
  onChange,
  searchable,
  loading,
}: {
  options: { value: V; label: string }[];
  selected: V[];
  onChange: (selected: V[]) => void;
  searchable?: boolean;
  loading?: boolean;
}) {
  const [term, setTerm] = useState("");
  const chosen = new Set(selected);
  const needle = term.trim().toLowerCase();

  const shown = options
    .filter((o) => !needle || chosen.has(o.value) || o.label.toLowerCase().includes(needle))
    .sort((a, b) => Number(chosen.has(b.value)) - Number(chosen.has(a.value)));

  const toggle = (value: V) =>
    onChange(chosen.has(value) ? selected.filter((v) => v !== value) : [...selected, value]);

  return (
    <div className="space-y-2">
      {searchable && (
        <div className="relative">
          <Search className="pointer-events-none absolute left-2.5 top-1/2 size-3.5 -translate-y-1/2 text-muted" aria-hidden />
          <input
            autoFocus
            className={cn(field, "pl-8")}
            placeholder="Search…"
            value={term}
            onChange={(e) => setTerm(e.target.value)}
            aria-label="Search the options"
          />
        </div>
      )}

      <div className="max-h-64 space-y-0.5 overflow-y-auto">
        {loading && <p className="px-1 py-2 text-xs text-muted">Loading…</p>}
        {!loading && shown.length === 0 && <p className="px-1 py-2 text-xs text-muted">Nothing found.</p>}
        {shown.map((o) => (
          <label
            key={o.value}
            className="flex cursor-pointer items-center gap-2 rounded px-1.5 py-1 hover:bg-surface-sunken"
          >
            <input
              type="checkbox"
              className="size-4 rounded border-subtle"
              checked={chosen.has(o.value)}
              onChange={() => toggle(o.value)}
            />
            <span className="truncate">{o.label}</span>
          </label>
        ))}
      </div>

      {selected.length > 0 && (
        <div className="flex justify-end border-t border-subtle pt-2">
          <Button variant="ghost" size="sm" onClick={() => onChange([])}>
            Clear
          </Button>
        </div>
      )}
    </div>
  );
}

function EditorActions({ onClear, onApply, submit }: { onClear: () => void; onApply?: () => void; submit?: boolean }) {
  return (
    <div className="flex justify-end gap-2 border-t border-subtle pt-2">
      <Button type="button" variant="ghost" size="sm" onClick={onClear}>
        Clear
      </Button>
      <Button type={submit ? "submit" : "button"} size="sm" onClick={onApply}>
        Apply
      </Button>
    </div>
  );
}
