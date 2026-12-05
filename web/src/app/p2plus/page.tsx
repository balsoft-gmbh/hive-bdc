"use client";
import Link from "next/link";
import { useRouter, useSearchParams } from "next/navigation";
import { Suspense, useEffect, useState } from "react";
import { Search } from "lucide-react";
import { Notice } from "@/components/notice";
import { PageHeading } from "@/components/page-heading";
import { api } from "@/lib/api";
import { germanDay, kindLabel, money, type InvoiceHit } from "@/lib/p2pluslogic";

type Status = { licensed: boolean; database: string; problem: string | null };

function InvoiceList() {
  const router = useRouter();
  const params = useSearchParams();
  const search = params.get("q") ?? "";
  const [text, setText] = useState(search);
  const [hits, setHits] = useState<InvoiceHit[] | null>(null);
  const [status, setStatus] = useState<Status | null>(null);
  const [error, setError] = useState("");

  useEffect(() => {
    api<Status>("/p2plus/status")
      .then(setStatus)
      .catch((e: Error) => setError(e.message));
  }, []);

  useEffect(() => {
    setText(search);
    setHits(null);
    setError("");
    api<InvoiceHit[]>(`/p2plus/invoices?q=${encodeURIComponent(search)}&top=100`)
      .then(setHits)
      .catch((e: Error) => setError(e.message));
  }, [search]);

  const submit = (e: React.FormEvent) => {
    e.preventDefault();
    router.push(`/p2plus/?q=${encodeURIComponent(text.trim())}`);
  };

  return (
    <>
      <PageHeading
        eyebrow="P2PLUS"
        title="Invoices"
        description="Open an invoice from P2Plus, rework it and save the result. P2Plus itself is only read."
      />
      {status && !status.licensed && <Notice kind="error">The licence of this installation does not include the P2Plus editor.</Notice>}
      {status?.licensed && status.database !== "reachable" && <Notice kind="error">{status.problem ?? "The P2Plus database is not reachable."}</Notice>}
      <form className="editor-search" role="search" onSubmit={submit}>
        <Search size={17} aria-hidden="true" />
        <input
          aria-label="Search invoices"
          placeholder="Invoice, project, order or customer"
          value={text}
          onChange={(e) => setText(e.target.value)}
        />
        <button className="button primary" type="submit">
          Search
        </button>
      </form>
      {error && <Notice kind="error">{error}</Notice>}
      <div className="panel table-panel">
        <div className="table-scroll">
          <table className="editor-table">
            <thead>
              <tr>
                <th>Invoice</th>
                <th>Printed no.</th>
                <th>Kind</th>
                <th>Date</th>
                <th>Customer</th>
                <th>Project</th>
                <th className="num">Gross</th>
                <th>Draft</th>
              </tr>
            </thead>
            <tbody>
              {hits === null && !error && (
                <tr>
                  <td colSpan={8} className="muted">
                    Reading P2Plus...
                  </td>
                </tr>
              )}
              {hits?.length === 0 && (
                <tr>
                  <td colSpan={8} className="muted">
                    No invoice matches {search ? `"${search}"` : "yet"}.
                  </td>
                </tr>
              )}
              {hits?.map((h) => (
                <tr key={h.invoiceNo}>
                  <td>
                    <Link href={`/p2plus/invoice/?no=${encodeURIComponent(h.invoiceNo)}`}>
                      <strong>{h.invoiceNo}</strong>
                    </Link>
                  </td>
                  <td>{h.numberPrinted}</td>
                  <td>{kindLabel(h.kind)}</td>
                  <td className="nowrap">{germanDay(h.date)}</td>
                  <td>{h.customer}</td>
                  <td>{h.projectNo}</td>
                  <td className="num">{money(h.gross)}</td>
                  <td>{h.hasDraft && <span className="badge amber">Saved</span>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>
    </>
  );
}

export default function P2PlusPage() {
  return (
    <Suspense>
      <InvoiceList />
    </Suspense>
  );
}
