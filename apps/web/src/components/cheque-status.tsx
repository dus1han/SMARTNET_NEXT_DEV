import { Badge } from "@/components/ui";

/** Where an issued cheque stands with the bank. */
export function ChequeStatusBadge({ status }: { status: string }) {
  const tone = status === "Realized" ? "success" : status === "Returned" ? "danger" : status === "Cancelled" ? "neutral" : "warning";

  return <Badge tone={tone}>{status === "Issued" ? "Not realized" : status}</Badge>;
}
