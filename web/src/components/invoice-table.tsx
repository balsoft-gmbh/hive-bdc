"use client";
import Link from "next/link";
import { Paperclip } from "lucide-react";
import { ExcelOrigin, WhoWhen } from "@/components/created-changed";
import { useT } from "@/components/i18n";
import { kindKey } from "@/i18n";
import { germanDay, money, type InvoiceHit } from "@/lib/p2pluslogic";

/** Where a row opens: a Hive BDC invoice by its id, a P2Plus one by its number. */
function rowLink(h: InvoiceHit) {
  return h.source === "hive" ? `/invoices/own/?id=${encodeURIComponent(h.id ?? "")}` : `/invoices/p2plus/?no=${encodeURIComponent(h.invoiceNo)}`;
}

/** The paperclip of a row with files; opens the invoice on its attachments. */
function Files({ hit }: { hit: InvoiceHit }) {
  const { t } = useT();
  const names = hit.attachments ?? [];
  if (names.length === 0) return null;
  const text = t("attach.inList", { count: names.length, names: names.join(", ") });
  return (
    <Link className="file-count" href={`${rowLink(hit)}&view=files`} title={text} aria-label={text}>
      <Paperclip size={13} aria-hidden="true" />
      {names.length}
    </Link>
  );
}

/** The invoice list; `hits` is null while it loads. One upload's invoices do not repeat its file name, and Project is there only when a row has one. */
export function InvoiceTable({ hits, empty, oneUpload = false }: { hits: InvoiceHit[] | null; empty: string; oneUpload?: boolean }) {
  const { t } = useT();
  const projects = !hits || hits.some((h) => h.projectNo);
  return (
    <div className="panel table-panel">
      <div className="table-scroll">
        <table className="editor-table invoice-table">
          <thead>
            <tr>
              <th>{t("list.colInvoice")}</th>
              <th>{t("list.colPrinted")}</th>
              <th>{t("list.colKind")}</th>
              <th>{t("list.colDate")}</th>
              <th>{t("list.colCustomer")}</th>
              {projects && <th>{t("list.colProject")}</th>}
              <th className="num">{t("list.colGross")}</th>
              <th>{t("list.colState")}</th>
              <th>{t("list.colCreated")}</th>
              <th>{t("list.colChanged")}</th>
            </tr>
          </thead>
          <tbody>
            {!hits?.length && (
              <tr>
                <td colSpan={10} className="muted">
                  {hits ? empty : t("list.reading")}
                </td>
              </tr>
            )}
            {hits?.map((h) => {
              const own = h.source === "hive";
              return (
                <tr key={own ? `hive:${h.id}` : `p2plus:${h.invoiceNo}`}>
                  <td>
                    <span className="invoice-cell">
                      <Link href={rowLink(h)}>
                        <strong>{h.invoiceNo || t("state.draft")}</strong>
                      </Link>
                      <span className={`badge source-tag ${own ? "source-invoice" : "source-p2plus"}`}>
                        {own ? t("source.invoice") : t("source.p2plus")}
                      </span>
                      <Files hit={h} />
                    </span>
                    {!oneUpload && !!h.uploadId && <ExcelOrigin id={h.uploadId} name={h.uploadName ?? ""} short />}
                  </td>
                  <td>{h.numberPrinted}</td>
                  <td>{t(kindKey(h.kind))}</td>
                  <td className="nowrap">{germanDay(h.date)}</td>
                  <td className="customer">{h.customer}</td>
                  {projects && <td>{h.projectNo}</td>}
                  <td className="num">{money(h.gross)}</td>
                  <td>
                    {own ? (
                      <span className={`badge ${h.status === "issued" ? "green" : "amber"}`}>
                        {h.status === "issued" ? t("state.issued") : t("state.draft")}
                      </span>
                    ) : (
                      h.hasDraft && <span className="badge amber">{t("state.saved")}</span>
                    )}
                  </td>
                  <td>
                    <WhoWhen at={h.createdAt} by={own ? h.createdBy : t("record.service")} />
                  </td>
                  <td>
                    <WhoWhen at={h.modifiedAt} by={h.modifiedBy} />
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
    </div>
  );
}