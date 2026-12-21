"use client";

/**
 * The invoice list.
 *
 * The invoices this app has raised — the new documents engine's first list screen. Outstanding is
 * derived from the receivables ledger on the server, never a stored column (B3); a cash invoice reads
 * as settled because its charge and its at-issue payment net to zero.
 *
 * Behind the Drafts tab is the other half: invoices that have been typed but not raised. They are kept
 * apart rather than mixed in — a draft has no number, posts nothing to the ledger and has no outstanding
 * figure to derive, so it belongs in neither this table nor any report built on it.
 *
 * The Items tab is the same raised invoices taken apart: one row per line, for finding what was sold and
 * at what price without opening each invoice in turn.
 */

import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useRouter } from "next/navigation";
import { useState } from "react";
import { ApiError } from "@/lib/api";
import { listCustomers } from "@/lib/customers";
import {
  getInvoiceLines,
  getInvoiceTypes,
  getInvoices,
  INVOICE_STATUSES,
  NO_INVOICE_FILTERS,
  type InvoiceFilters,
  type InvoiceStatusFilter,
  type InvoiceSummary,
} from "@/lib/invoices";
import { daysDueLabel } from "@/lib/period";
import { FIRST_PAGE } from "@/lib/paging";
import { DRAFT_INVOICE } from "@/lib/drafts";
import { PageHeader } from "@/components/shell/app-shell";
import { Plus } from "lucide-react";
import {
  CheckListEditor,
  DataTable,
  DateRangeEditor,
  NumberRangeEditor,
  type ColumnDef,
  type ColumnFilter,
} from "@/components/data-table";
import { DocumentViewFilter, DraftsPanel, type DocumentView } from "@/components/documents/drafts-panel";
import { LinesPanel } from "@/components/documents/lines-panel";
import { formatMoney, formatReportDate } from "@/components/reports";
import { Badge, Button, ErrorBanner, FadeIn } from "@/components/ui";

export default function InvoicesPage() {
  const router = useRouter();
  const [page, setPage] = useState(FIRST_PAGE);
  const [search, setSearch] = useState("");
  const [view, setView] = useState<DocumentView>("issued");
  const [filters, setFilters] = useState<InvoiceFilters>(NO_INVOICE_FILTERS);

  // Any filter change starts again at page 1 — the page you were on rarely exists in the new result.
  const filter = (change: Partial<InvoiceFilters>) => {
    setFilters((current) => ({ ...current, ...change }));
    setPage(FIRST_PAGE);
  };

  const invoices = useQuery({
    queryKey: ["invoices", page, search, filters],
    queryFn: () => getInvoices({ page, search, filters }),
    // Keeps the current page on screen while the next one loads, so paging does not blink through
    // an empty table.
    placeholderData: keepPreviousData,
  });
  const error = invoices.error as ApiError | null;

  return (
    <FadeIn className="space-y-6">
      <PageHeader
        title="Invoices"
        description="Every invoice raised in the new system, newest first. The outstanding figure is derived from the ledger."
      />

      <DocumentViewFilter
        view={view}
        onChange={setView}
        docType={DRAFT_INVOICE}
        issuedLabel="Invoices"
        linesLabel="Items"
      />

      {view === "drafts" ? (
        <DraftsPanel
          docType={DRAFT_INVOICE}
          resumeHref="/invoices/new"
          noun="invoice"
          partyLabel="Customer"
          printable
        />
      ) : view === "lines" ? (
        <LinesPanel
          queryKey="invoice-lines"
          fetchPage={async (params) => {
            const paged = await getInvoiceLines(params);
            return {
              ...paged,
              rows: paged.rows.map((l) => ({ ...l, documentId: l.invoiceId, documentNumber: l.invoiceNumber })),
            };
          }}
          noun="Invoice"
          hrefFor={(id) => `/invoices/${id}`}
        />
      ) : (
        <>
          {error && <ErrorBanner message={error.message} correlationId={error.correlationId} />}

          <DataTable
            columns={columns}
            rows={invoices.data?.rows}
            loading={invoices.isPending}
            // The server searches number and customer name; this stays as the description of what is
            // searchable, and is unused in server mode.
            searchable={(row) => `${row.number} ${row.purchaseOrderNo ?? ""} ${row.customerName ?? ""}`}
            server={{
              total: invoices.data?.total ?? 0,
              page,
              onPageChange: setPage,
              search,
              onSearchChange: setSearch,
            }}
            searchPlaceholder="Search by number, PO number or customer…"
            defaultSort={{ id: "date", desc: true }}
            columnFilters={columnFilters(filters, filter)}
            onClearFilters={() => filter(NO_INVOICE_FILTERS)}
            actions={
              <Button size="sm" onClick={() => router.push("/invoices/new")}>
                <Plus />
                New invoice
              </Button>
            }
            // Both new and legacy invoices open the read view — the detail endpoint serves either.
            rowHref={(row) => `/invoices/${row.id}`}
            empty={{
              title: "No invoices yet",
              description: "Invoices raised in the new system appear here.",
            }}
          />
        </>
      )}
    </FadeIn>
  );
}

const columns: ColumnDef<InvoiceSummary, unknown>[] = [
  // Date leads and the list opens newest-first: an invoice is looked for by when it was raised far
  // more often than by its number.
  {
    id: "date",
    accessorFn: (row) => row.date,
    header: "Date",
    cell: ({ row }) => <span className="whitespace-nowrap text-muted">{formatReportDate(row.original.date)}</span>,
  },
  {
    id: "number",
    accessorFn: (row) => row.number,
    header: "Number",
    cell: ({ row }) => (
      <span className="flex items-center gap-2">
        <span className="font-medium text-text">{row.original.number}</span>
        {/* Adopted from the old system — its stored figures, read-only (no new-side detail view). */}
        {row.original.origin === "legacy" && <Badge tone="neutral">Legacy</Badge>}
      </span>
    ),
  },
  {
    // The customer's own order number — what they quote back when they query an invoice.
    id: "po",
    accessorFn: (row) => row.purchaseOrderNo ?? "",
    header: "PO No",
    cell: ({ row }) => <span className="whitespace-nowrap text-text">{row.original.purchaseOrderNo ?? "—"}</span>,
  },
  {
    id: "customer",
    accessorFn: (row) => row.customerName ?? "",
    header: "Customer",
    cell: ({ row }) => <span className="text-text">{row.original.customerName ?? "—"}</span>,
  },
  {
    id: "type",
    accessorFn: (row) => row.type,
    header: "Type",
    cell: ({ row }) => <Badge tone="neutral">{row.original.type}</Badge>,
  },
  {
    id: "total",
    accessorFn: (row) => row.total,
    header: "Total",
    meta: { align: "right" },
    // Right-aligned like Outstanding — it is a money value in the same column band.
    cell: ({ row }) => <span className="tabular font-medium text-text">{formatMoney(row.original.total)}</span>,
  },
  {
    id: "outstanding",
    accessorFn: (row) => row.outstanding,
    header: "Outstanding",
    meta: { align: "right" },
    cell: ({ row }) => {
      // Derived: zero means the ledger says it is settled (a paid credit invoice, or any cash one). An
      // unpaid invoice shows how long it has been due, in the badge itself ("2 days due").
      const settled = row.original.outstanding <= 0;
      return (
        <span className="flex items-center justify-end gap-3">
          <span className="tabular text-text">{formatMoney(row.original.outstanding)}</span>
          {/* Fixed-width badge slot so the amounts stay right-aligned down the column whatever the
              badge reads ("Paid" vs "45 days due"). */}
          <span className="inline-flex w-28 shrink-0 justify-start">
            {/* Fully on the suspended account reads Suspended, not Paid — nothing was received. */}
            {settled && (row.original.suspended ?? 0) > 0 ? (
              <Badge tone="neutral">Suspended</Badge>
            ) : (
              <Badge tone={settled ? "success" : "warning"}>
                {settled ? "Paid" : daysDueLabel(row.original.date)}
              </Badge>
            )}
          </span>
        </span>
      );
    },
  },
];

/**
 * The column filters. Every one that is set narrows the list on the server, together with the others
 * and with the search box; the ticks inside one filter are alternatives.
 */
function columnFilters(
  f: InvoiceFilters,
  set: (change: Partial<InvoiceFilters>) => void,
): Record<string, ColumnFilter> {
  const range = (low?: string, high?: string) =>
    low && high ? `${low} – ${high}` : low ? `from ${low}` : `up to ${high}`;
  const list = (values: string[]) => (values.length <= 2 ? values.join(", ") : `${values[0]} + ${values.length - 1} more`);

  return {
    date: {
      active: Boolean(f.dateFrom || f.dateTo),
      summary: `Date: ${range(f.dateFrom && formatReportDate(f.dateFrom), f.dateTo && formatReportDate(f.dateTo))}`,
      render: (close) => (
        <DateRangeEditor
          from={f.dateFrom}
          to={f.dateTo}
          onApply={(dateFrom, dateTo) => set({ dateFrom, dateTo })}
          close={close}
        />
      ),
      onClear: () => set({ dateFrom: undefined, dateTo: undefined }),
    },
    number: {
      active: f.origin !== undefined,
      summary: f.origin === "new" ? "Raised in this app" : "Legacy only",
      render: () => (
        <CheckListEditor
          options={[
            { value: "new", label: "Raised in this app" },
            { value: "legacy", label: "Legacy (old system)" },
          ]}
          selected={f.origin ? [f.origin] : []}
          // One or the other; ticking the second replaces the first, and both would be no filter at all.
          onChange={(values) => set({ origin: values.at(-1) as InvoiceFilters["origin"] })}
        />
      ),
      onClear: () => set({ origin: undefined }),
    },
    customer: {
      active: f.customers.length > 0,
      summary: `Customer: ${list(f.customers.map((c) => c.name))}`,
      render: () => <CustomerFilter selected={f.customers} onChange={(customers) => set({ customers })} />,
      onClear: () => set({ customers: [] }),
    },
    type: {
      active: f.types.length > 0,
      summary: `Type: ${list(f.types)}`,
      render: () => <TypeFilter selected={f.types} onChange={(types) => set({ types })} />,
      onClear: () => set({ types: [] }),
    },
    total: {
      active: f.minTotal != null || f.maxTotal != null,
      summary: `Total: ${range(
        f.minTotal != null ? formatMoney(f.minTotal) : undefined,
        f.maxTotal != null ? formatMoney(f.maxTotal) : undefined,
      )}`,
      render: (close) => (
        <NumberRangeEditor
          min={f.minTotal}
          max={f.maxTotal}
          onApply={(minTotal, maxTotal) => set({ minTotal, maxTotal })}
          close={close}
        />
      ),
      onClear: () => set({ minTotal: undefined, maxTotal: undefined }),
    },
    outstanding: {
      active: f.statuses.length > 0,
      summary: `Status: ${list(f.statuses.map((s) => INVOICE_STATUSES.find((o) => o.value === s)?.label ?? s))}`,
      render: () => (
        <CheckListEditor<InvoiceStatusFilter>
          options={[...INVOICE_STATUSES]}
          selected={f.statuses}
          onChange={(statuses) => set({ statuses })}
        />
      ),
      onClear: () => set({ statuses: [] }),
    },
  };
}

/** Customers to tick, loaded when the filter is first opened rather than with every visit to the list. */
function CustomerFilter({
  selected,
  onChange,
}: {
  selected: InvoiceFilters["customers"];
  onChange: (customers: InvoiceFilters["customers"]) => void;
}) {
  const customers = useQuery({ queryKey: ["customers"], queryFn: listCustomers, staleTime: 5 * 60_000 });
  const names = new Map((customers.data ?? []).map((c) => [c.code, c.name]));
  for (const c of selected) names.set(c.code, c.name);

  return (
    <CheckListEditor
      searchable
      loading={customers.isPending}
      options={[...names].map(([value, label]) => ({ value, label })).sort((a, b) => a.label.localeCompare(b.label))}
      selected={selected.map((c) => c.code)}
      onChange={(codes) => onChange(codes.map((code) => ({ code, name: names.get(code) ?? code })))}
    />
  );
}

/** The invoice types actually in use, from the server. */
function TypeFilter({ selected, onChange }: { selected: string[]; onChange: (types: string[]) => void }) {
  const types = useQuery({ queryKey: ["invoice-types"], queryFn: getInvoiceTypes, staleTime: 5 * 60_000 });

  return (
    <CheckListEditor
      loading={types.isPending}
      options={(types.data ?? []).map((t) => ({ value: t, label: t }))}
      selected={selected}
      onChange={onChange}
    />
  );
}
