"use client";

/**
 * One cheque, in full — Phase 7, slice 2.
 *
 * This app's own cheque or a legacy one. Void is soft and reason-gated (not the legacy hard delete), and only
 * for this app's own cheques.
 *
 * A cheque may be printed as many times as it needs to be — paper jams — so the print button never locks.
 * Every print is audited, which is what the register's count and the History panel below are reading.
 */

import { useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useParams, useRouter } from "next/navigation";
import Link from "next/link";
import { ArrowLeft, Check, CornerDownLeft, Printer, Trash2, Undo2 } from "lucide-react";
import { ApiError } from "@/lib/api";
import { getCheque, realizeCheque, returnCheque, undoRealizeCheque, voidCheque } from "@/lib/cheques";
import { me } from "@/lib/auth";
import { today } from "@/lib/period";
import { ChequeStatusBadge } from "@/components/cheque-status";
import { PageHeader } from "@/components/shell/app-shell";
import { History } from "@/components/history/history";
import { PrintPreview } from "@/components/print-preview";
import { formatMoney, formatReportDate } from "@/components/reports";
import { Badge, Button, Card, Dialog, ErrorBanner, FadeIn, Input, Skeleton, toast } from "@/components/ui";

export default function ChequeViewPage() {
  const { id } = useParams<{ id: string }>();
  const chequeId = Number(id);
  const router = useRouter();
  const queryClient = useQueryClient();

  const cheque = useQuery({
    queryKey: ["cheque", chequeId],
    queryFn: () => getCheque(chequeId),
    enabled: Number.isFinite(chequeId),
  });
  const user = useQuery({ queryKey: ["me"], queryFn: me });

  const [dialog, setDialog] = useState<"realize" | keyof typeof actions | null>(null);

  function done(message: string) {
    setDialog(null);
    toast.success(message);
    // A return voids a payment and reopens its bill, so what the other screens hold is out of date too.
    void queryClient.invalidateQueries();
  }

  // A cheque raised from the new-cheque form arrives with ?print=1, so the overlay comes up ready to
  // print without the user having to go looking for it.
  //
  // Read in a lazy initialiser rather than an effect: this is a one-shot read of a flag, so there is no
  // second render to provoke and nothing to keep in sync. Read from location rather than
  // useSearchParams(), which forces the page under a Suspense boundary at build time.
  const [printing, setPrinting] = useState(
    () => typeof window !== "undefined" && new URLSearchParams(window.location.search).get("print") === "1",
  );
  const error = cheque.error as ApiError | null;
  const data = cheque.data;
  const isLegacy = data?.origin === "legacy";
  const canModify = data != null && !isLegacy && (user.data?.permissions.includes("cheques") ?? false);

  return (
    <FadeIn className="space-y-6">
      <Link href="/cheques" className="inline-flex items-center gap-1.5 text-sm text-muted transition-colors hover:text-text">
        <ArrowLeft className="size-4" aria-hidden />
        All cheques
      </Link>

      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="flex flex-wrap items-center gap-3">
          <PageHeader
            title={data ? `Cheque · ${formatMoney(data.amount)}` : "Cheque"}
            description={data ? `${data.payTo} · ${data.chequeDate ? formatReportDate(data.chequeDate) : "—"}` : undefined}
          />
          {data && <ChequeStatusBadge status={data.status} />}
          {isLegacy && <Badge tone="neutral">Legacy</Badge>}
        </div>
        <div className="flex flex-wrap items-center gap-2">
          {/* Print only — no download. A cheque overlay is meant for the stationery in the printer, and
              a saved copy of one is a negotiable instrument sitting in somebody's downloads folder.
              Never disabled after the first print either: a cheque that jams has to be printed again,
              and a system that refuses just means somebody writes the second one out by hand. */}
          {data && (
            <Button variant="secondary" onClick={() => setPrinting(true)}>
              <Printer />
              Print
            </Button>
          )}
          {canModify && data.status === "Issued" && (
            <Button onClick={() => setDialog("realize")}>
              <Check />
              Realized
            </Button>
          )}
          {canModify && data.status === "Realized" && (
            <Button variant="secondary" onClick={() => setDialog("undo")}>
              <Undo2 />
              Undo realized
            </Button>
          )}
          {canModify && (data.status === "Issued" || data.status === "Realized") && (
            <Button variant="secondary" onClick={() => setDialog("return")}>
              <CornerDownLeft />
              Returned
            </Button>
          )}
          {canModify && (
            <Button variant="secondary" onClick={() => setDialog("void")}>
              <Trash2 />
              Void
            </Button>
          )}
        </div>
      </div>

      {error && <ErrorBanner message={error.message} correlationId={error.correlationId} />}

      {cheque.isPending && <Skeleton className="h-40" />}

      {data && (
        <>
          <div className="grid gap-4 md:grid-cols-2 lg:grid-cols-3">
            <Detail label="Company" value={data.companyName ?? "—"} />
            <Detail label="Pay to" value={data.payTo || "—"} sub={data.entryType === "Supplier" ? (data.supplierName ?? data.supplierCode ?? undefined) : undefined} />
            <Detail label="Entry" value={data.entryType} />
            <Detail label="Bank" value={data.bank || "—"} />
            <Detail label="Cheque no." value={data.chequeNumber || "—"} />
            <Detail label="Amount" value={formatMoney(data.amount)} />
            <Detail label="Cheque date" value={data.chequeDate ? formatReportDate(data.chequeDate) : "—"} />
            <Detail label="Due date" value={data.dueDate ? formatReportDate(data.dueDate) : "—"} />
            {data.status === "Realized" && (
              <Detail label="Realized on" value={data.realizedOn ? formatReportDate(data.realizedOn) : "Date not recorded"} />
            )}
            <Detail
              label="Printed"
              value={data.printCount === 0 ? "Not printed" : `${data.printCount} time${data.printCount === 1 ? "" : "s"}`}
              sub={data.lastPrintedAt ? `Last ${formatReportDate(data.lastPrintedAt)}` : undefined}
            />
          </div>

          <Card className="p-5">
            <h2 className="mb-4 text-sm font-semibold uppercase tracking-wider text-muted">History</h2>
            {isLegacy && (
              <p className="mb-3 text-sm text-muted">
                Imported from the legacy system — anything before the migration lives in the old app.
              </p>
            )}
            <History entityType="Cheque" entityId={chequeId} />
          </Card>

          {dialog === "realize" && (
            <RealizeDialog
              dueDate={data.dueDate ?? null}
              onClose={() => setDialog(null)}
              chequeId={chequeId}
              rowVersion={data.rowVersion}
              onDone={() => done("Cheque marked realized.")}
            />
          )}
          {dialog && dialog !== "realize" && (
            <ReasonDialog
              action={dialog}
              onClose={() => setDialog(null)}
              chequeId={chequeId}
              rowVersion={data.rowVersion}
              onDone={() => {
                done(actions[dialog].done);
                if (dialog === "void") router.push("/cheques");
              }}
            />
          )}

          <PrintPreview
            open={printing}
            onOpenChange={setPrinting}
            path={`/api/cheques/${chequeId}/pdf`}
            title={`Cheque ${data.chequeNumber || ""}`.trim()}
            // Fetching it records the print, so the count, the register and the timeline are all stale
            // the moment the preview loads.
            onLoaded={() => {
              void queryClient.invalidateQueries({ queryKey: ["cheque", chequeId] });
              void queryClient.invalidateQueries({ queryKey: ["cheques"] });
              void queryClient.invalidateQueries({ queryKey: ["history", "Cheque", String(chequeId)] });
            }}
          />
        </>
      )}
    </FadeIn>
  );
}

/** What can be done to a cheque that needs a reason on the audit trail. */
const actions = {
  return: {
    title: "Mark cheque returned",
    description: "The bank returned it, or it was stopped. The payment it made is voided, so the bill is owed again.",
    confirm: "Mark returned",
    placeholder: "Why was this cheque returned?",
    done: "Cheque marked returned.",
    run: returnCheque,
  },
  undo: {
    title: "Undo realized",
    description: "Puts the cheque back to not realized, and the money back to where it was before.",
    confirm: "Undo realized",
    placeholder: "Why was it marked realized?",
    done: "Cheque is not realized again.",
    run: undoRealizeCheque,
  },
  void: {
    title: "Void cheque",
    description: "Soft-deleted and audited — its history is kept (the legacy delete removed the row).",
    confirm: "Void",
    placeholder: "Why is this cheque being voided?",
    done: "Cheque voided.",
    run: voidCheque,
  },
};

function ReasonDialog({ action, onClose, chequeId, rowVersion, onDone }: {
  action: keyof typeof actions;
  onClose: () => void;
  chequeId: number;
  rowVersion: number;
  onDone: () => void;
}) {
  const [reason, setReason] = useState("");
  const { submit, submitting, error } = useSubmit(() => actions[action].run(chequeId, rowVersion, reason), onDone);
  const { title, description, confirm, placeholder } = actions[action];

  return (
    <Dialog
      open
      onOpenChange={onClose}
      title={title}
      description={description}
      footer={
        <>
          <Button variant="secondary" onClick={onClose} disabled={submitting}>Cancel</Button>
          <Button onClick={submit} pending={submitting} disabled={reason.trim().length < 10}>{confirm}</Button>
        </>
      }
    >
      <div className="space-y-4">
        {error && <ErrorBanner message={error.message} correlationId={error.correlationId} />}
        <Input
          label="Reason"
          value={reason}
          onChange={(e) => setReason(e.target.value)}
          hint="At least 10 characters — recorded on the audit trail."
          placeholder={placeholder}
        />
      </div>
    </Dialog>
  );
}

function RealizeDialog({ dueDate, onClose, chequeId, rowVersion, onDone }: {
  dueDate: string | null;
  onClose: () => void;
  chequeId: number;
  rowVersion: number;
  onDone: () => void;
}) {
  // Usually the due date; a cheque is not paid before it, but the date on the statement is what counts.
  const [date, setDate] = useState(dueDate && dueDate <= today() ? dueDate : today());
  const { submit, submitting, error } = useSubmit(() => realizeCheque(chequeId, rowVersion, date), onDone);

  return (
    <Dialog
      open
      onOpenChange={onClose}
      title="Mark cheque realized"
      description="The bank has paid this cheque."
      footer={
        <>
          <Button variant="secondary" onClick={onClose} disabled={submitting}>Cancel</Button>
          <Button onClick={submit} pending={submitting} disabled={!date}>Mark realized</Button>
        </>
      }
    >
      <div className="space-y-4">
        {error && <ErrorBanner message={error.message} correlationId={error.correlationId} />}
        <Input
          label="Realized on"
          type="date"
          value={date}
          max={today()}
          onChange={(e) => setDate(e.target.value)}
          hint="The date on the bank statement."
        />
      </div>
    </Dialog>
  );
}

function useSubmit(run: () => Promise<unknown>, onDone: () => void) {
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<ApiError | null>(null);

  async function submit() {
    setSubmitting(true);
    setError(null);
    try {
      await run();
      onDone();
    } catch (e) {
      setError(e as ApiError);
      setSubmitting(false);
    }
  }

  return { submit, submitting, error };
}

function Detail({ label, value, sub }: { label: string; value: string; sub?: string }) {
  return (
    <Card className="p-4">
      <p className="stat-label text-xs font-semibold uppercase tracking-wider">{label}</p>
      <p className="mt-1 font-medium text-text">{value}</p>
      {sub && <p className="text-sm text-muted">{sub}</p>}
    </Card>
  );
}
