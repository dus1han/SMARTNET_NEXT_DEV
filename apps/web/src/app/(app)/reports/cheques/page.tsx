"use client";

/**
 * Cheques report (chequerpt) — cheques by period, or by where they stand with the bank. On the spine; the export additionally fixes the
 * legacy one-cell overwrite (created-by / created-at / printed-at are separate) and derives the
 * amount-in-words rather than reading the null column.
 */

import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { AlertTriangle, Banknote, CalendarClock, Check, Clock } from "lucide-react";
import { ApiError } from "@/lib/api";
import { chequeReportExportUrl, getChequeReport, type ChequeFilter, type ChequeRow } from "@/lib/reports";
import { ChequeStatusBadge } from "@/components/cheque-status";
import { PageHeader } from "@/components/shell/app-shell";
import { DataTable, type ColumnDef } from "@/components/data-table";
import { ReportFilterBar, StatTile, formatMoney, formatReportDate , useReportFilters } from "@/components/reports";
import { AnimatedNumber, ErrorBanner, FadeIn, Select } from "@/components/ui";

export default function ChequesReportPage() {
  const { from, setFrom, to, setTo, company, setCompany } = useReportFilters();
  const [status, setStatus] = useState<ChequeFilter>("");
  // These two are a position as of today, so a date range has nothing to narrow.
  const asOfToday = status === "future" || status === "due";

  const report = useQuery({
    queryKey: ["cheque-report", from, to, company, status],
    queryFn: () => getChequeReport({ from, to }, company, status),
  });

  const loadError = report.error as ApiError | null;
  const data = report.data;

  return (
    <FadeIn className="space-y-6">
      <PageHeader
        title="Cheques"
        description="Cheques by date for the company you are working in. The export lists each one with its amount in words."
      />

      <ReportFilterBar from={from} to={to} onFrom={setFrom} onTo={setTo} company={company} onCompany={setCompany} showDates={!asOfToday}>
        <Select label="Show" value={status} onChange={(e) => setStatus(e.target.value as ChequeFilter)} className="w-56">
          <option value="">All cheques</option>
          <option value="realized">Realized cheques</option>
          <option value="future">Future cheques</option>
          <option value="due">Due, not realized</option>
          <option value="returned">Returned or cancelled</option>
        </Select>
      </ReportFilterBar>

      {loadError && <ErrorBanner message={loadError.message} correlationId={loadError.correlationId} />}

      <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-4">
        <StatTile
          label={data ? `Total · ${data.count} cheque${data.count === 1 ? "" : "s"}` : "Total"}
          icon={Banknote}
          color="indigo"
          value={data ? <AnimatedNumber value={data.total} format={formatMoney} /> : "—"}
        />
        <StatTile
          label="Realized"
          icon={Check}
          color="emerald"
          delayMs={70}
          value={data ? <AnimatedNumber value={data.realizedTotal} format={formatMoney} /> : "—"}
        />
        <StatTile
          label="Future"
          icon={CalendarClock}
          color="slate"
          delayMs={140}
          value={data ? <AnimatedNumber value={data.futureTotal} format={formatMoney} /> : "—"}
        />
        <StatTile
          label="Due, not realized"
          icon={Clock}
          color="amber"
          delayMs={210}
          value={data ? <AnimatedNumber value={data.dueTotal} format={formatMoney} /> : "—"}
        />
      </div>

      {data && data.flaggedCount > 0 && (
        <p className="flex items-center gap-2 text-sm text-warning-text">
          <AlertTriangle className="size-4" aria-hidden />
          {data.flaggedCount} cheque{data.flaggedCount === 1 ? "" : "s"} carry a value we could not read
          from the legacy data.
        </p>
      )}

      <DataTable
        columns={columns}
        rows={data?.rows}
        loading={report.isPending}
        defaultSort={{ id: "date", desc: true }}
        searchable={(r) => `${r.payTo ?? ""} ${r.bank ?? ""} ${r.chequeNo ?? ""} ${r.createdBy ?? ""}`}
        searchPlaceholder="Search cheques…"
        exportUrl={chequeReportExportUrl({ from, to }, company, status)}
        exportFilename="cheques.xlsx"
        empty={asOfToday
          ? { title: "No cheques here", description: "Nothing is waiting to be realized in this view." }
          : { title: "No cheques in this period", description: "Widen the date range." }}
      />
    </FadeIn>
  );
}

const columns: ColumnDef<ChequeRow, unknown>[] = [
  {
    id: "date",
    header: "Date",
    accessorFn: (row) => row.chequeDate ?? "",
    cell: ({ row }) => {
      const r = row.original;
      return (
        <div className="flex items-center gap-2">
          <span className="text-text">{formatReportDate(r.chequeDate)}</span>
          {r.hasDataIssue && (
            <AlertTriangle className="size-4 shrink-0 text-warning-text" aria-label="Unreadable legacy value" />
          )}
        </div>
      );
    },
  },
  {
    id: "due",
    header: "Due",
    accessorFn: (row) => row.dueDate ?? "",
    cell: ({ row }) => <span className="whitespace-nowrap text-text">{formatReportDate(row.original.dueDate)}</span>,
  },
  {
    id: "payTo",
    header: "Pay to",
    accessorFn: (row) => row.payTo ?? "",
    cell: ({ row }) => <span className="text-text">{row.original.payTo || <span className="text-muted">—</span>}</span>,
  },
  {
    id: "amount",
    header: "Amount",
    meta: { align: "right" },
    accessorFn: (row) => row.amount,
    cell: ({ row }) => <span className="tabular text-text">{formatMoney(row.original.amount)}</span>,
  },
  {
    id: "status",
    header: "Status",
    accessorFn: (row) => row.status,
    cell: ({ row }) => <ChequeStatusBadge status={row.original.status} />,
  },
  {
    id: "realizedOn",
    header: "Realized on",
    accessorFn: (row) => row.realizedOn ?? "",
    cell: ({ row }) => {
      const { status, realizedOn } = row.original;
      return (
        <span className="whitespace-nowrap text-muted">
          {realizedOn ? formatReportDate(realizedOn) : status === "Realized" ? "Not recorded" : "—"}
        </span>
      );
    },
  },
  {
    id: "bank",
    header: "Bank",
    accessorFn: (row) => row.bank ?? "",
    cell: ({ row }) => <span className="text-muted">{row.original.bank || "—"}</span>,
  },
  {
    id: "chequeNo",
    header: "Cheque no",
    accessorFn: (row) => row.chequeNo ?? "",
    cell: ({ row }) => <span className="tabular text-muted">{row.original.chequeNo || "—"}</span>,
  },
  {
    id: "createdBy",
    header: "Created by",
    accessorFn: (row) => row.createdBy ?? "",
    cell: ({ row }) => <span className="text-muted">{row.original.createdBy || "—"}</span>,
  },
];
