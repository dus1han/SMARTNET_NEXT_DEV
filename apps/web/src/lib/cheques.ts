import type {
  CreateChequeRequest,
  ChequeCreatedResponse,
  ChequeDetail,
  ChequeSummary,
  ChequesDueSoon,
} from "@smartnet/api-client";
import { api } from "./api";
import type { CompanyFilter } from "./reports";

// Generated from the API's OpenAPI schema — see packages/api-client. Re-exported, never redeclared.
export type {
  CreateChequeRequest,
  ChequeCreatedResponse,
  ChequeDetail,
  ChequeSummary,
  ChequesDueSoon,
  ChequeDueSoonRow,
} from "@smartnet/api-client";

/**
 * The cheques becoming bankable in the next two business days — what the dashboard warns about.
 *
 * The window is the server's, not the browser's: it decides what "today" is and does the business-day
 * arithmetic, so a machine with a wrong clock cannot warn about the wrong days.
 */
export const getChequesDueSoon = (company: CompanyFilter) =>
  api<ChequesDueSoon>(
    `/api/cheques/due-soon${company === "all" ? "" : `?company=${company}`}`,
  );

/** The cheques this app has recorded and the legacy ones adopted, newest first. */
export const getCheques = () => api<ChequeSummary[]>("/api/cheques");

/** One cheque in full — this app's own or a legacy one. */
export const getCheque = (id: number) => api<ChequeDetail>(`/api/cheques/${id}`);

/** Record a cheque — a standalone written record; dual-writes the legacy row for the ChequeReport. */
export const createCheque = (request: CreateChequeRequest) =>
  api<ChequeCreatedResponse>("/api/cheques", { method: "POST", body: request });

/** The bank paid it, on this date. */
export const realizeCheque = (id: number, expectedRowVersion: number, realizedOn: string) =>
  api<void>(`/api/cheques/${id}/realize`, { method: "POST", body: { realizedOn, expectedRowVersion } });

/** It was marked realized by mistake. */
export const undoRealizeCheque = (id: number, expectedRowVersion: number, reason: string) =>
  api<void>(`/api/cheques/${id}/undo-realize?expectedRowVersion=${expectedRowVersion}`, { method: "POST", reason });

/** The bank returned it, or it was stopped — voids the payment it made, so the bill is owed again. */
export const returnCheque = (id: number, expectedRowVersion: number, reason: string) =>
  api<void>(`/api/cheques/${id}/return?expectedRowVersion=${expectedRowVersion}`, { method: "POST", reason });

/** Void a cheque — soft, reason-gated. A stale row_version is a 409. */
export const voidCheque = (id: number, expectedRowVersion: number, reason: string) =>
  api<void>(`/api/cheques/${id}?expectedRowVersion=${expectedRowVersion}`, { method: "DELETE", reason });
