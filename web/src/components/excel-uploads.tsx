"use client";
import Link from "next/link";
import { useRouter } from "next/navigation";
import { useEffect, useRef, useState } from "react";
import { Download } from "lucide-react";
import { useT } from "@/components/i18n";
import { InvoiceTable } from "@/components/invoice-table";
import { Notice } from "@/components/notice";
import { PageHeading } from "@/components/page-heading";
import { useCompany } from "@/components/p2plus-company";
import { BackLink } from "@/components/p2plus-fields";
import { api } from "@/lib/api";
import { recordTime, uploadLink, type ExcelUpload, type InvoiceHit } from "@/lib/p2pluslogic";

const fileLink = (id: number) => `/api/invoices/upload/file?id=${id}`;

/** The invoices of one dropped Excel file. Another company chosen in the sidebar goes back to its list. */
export function UploadInvoices({ id }: { id: string }) {
  const { t, error: message } = useT();
  const router = useRouter();
  const { code } = useCompany();
  const opened = useRef<string | null>(null);
  const [upload, setUpload] = useState<ExcelUpload | null | undefined>(undefined);
  const [hits, setHits] = useState<InvoiceHit[] | null>(null);
  const [error, setError] = useState("");
  useEffect(() => {
    if (code === null) return;
    if (opened.current !== null && opened.current !== code) router.push("/invoices/");
    opened.current = code;
  }, [code, router]);
  useEffect(() => {
    let live = true;
    Promise.all([api<ExcelUpload[]>("/invoices/uploads"), api<InvoiceHit[]>(`/invoices?upload=${encodeURIComponent(id)}`)])
      .then(([all, rows]) => {
        if (!live) return;
        setUpload(all.find((u) => String(u.id) === id) ?? null);
        setHits(rows);
      })
      .catch((e) => live && setError(message(e)));
    return () => {
      live = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [id]);
  return (
    <>
      <BackLink />
      <PageHeading
        eyebrow={t("nav.section")}
        title={upload ? <span className="file-name">{t("import.result", { file: upload.name })}</span> : t("upload.title")}
        description={upload ? t("upload.about", { kind: upload.profile, when: recordTime(upload.at), who: upload.by }) : undefined}
        actions={
          upload ? (
            <>
              <Link className="button secondary" href="/history/?source=excel">
                {t("upload.all")}
              </Link>
              <a className="button secondary" href={fileLink(upload.id)} download aria-label={t("upload.downloadFile", { file: upload.name })}>
                <Download size={15} aria-hidden="true" /> Excel
              </a>
            </>
          ) : undefined
        }
      />
      {error && <Notice kind="error">{error}</Notice>}
      {upload === null && <Notice kind="error">{t("upload.gone")}</Notice>}
      {upload !== null && !error && <InvoiceTable hits={hits} empty={t("upload.empty")} oneUpload />}
    </>
  );
}