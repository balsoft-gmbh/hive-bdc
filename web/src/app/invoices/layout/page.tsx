"use client";
import Link from "next/link";
import { useCallback, useEffect, useRef, useState } from "react";
import { Download, ImageUp, Upload } from "lucide-react";
import { Notice } from "@/components/notice";
import { PageHeading } from "@/components/page-heading";
import { useCompany, useEditorMe } from "@/components/p2plus-company";
import { useT } from "@/components/i18n";
import { api } from "@/lib/api";
import { changedTexts, sizeLabel, type LayoutInfo } from "@/lib/p2pluslogic";

// The letterhead of the company chosen in the header: its images (logo, badges) to replace, its fixed texts (sender line,
// footer, closing text) to change, and the whole .docx to download for Word and upload again. Every change keeps the
// previous file as a backup next to it.

type Saved = LayoutInfo & { backup: string | null };

export default function LayoutPage() {
  const { t, error: message } = useT();
  const me = useEditorMe();
  const ro = me !== null && !me.manageCompanies;
  const partLabel = (part: string) => {
    if (part === "body") return t("layout.page");
    const m = /^(header|footer)(\d+)$/.exec(part);
    return m ? t(m[1] === "header" ? "layout.header" : "layout.footer", { n: m[2] }) : part;
  };
  const { list, code } = useCompany();
  const company = list?.companies.find((c) => c.code === code);
  const [info, setInfo] = useState<LayoutInfo | null>(null);
  const [texts, setTexts] = useState<Record<string, string>>({});
  const [error, setError] = useState("");
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState("");
  const [stamp, setStamp] = useState(0);
  const upload = useRef<HTMLInputElement>(null);

  const take = (l: LayoutInfo) => {
    setInfo(l);
    setTexts(Object.fromEntries(l.texts.map((x) => [x.id, x.text])));
    setStamp(Date.now());
  };

  const load = useCallback(() => {
    if (!company?.layout) return;
    setError("");
    setInfo(null);
    api<LayoutInfo>(`/invoices/layout?company=${encodeURIComponent(company.code)}`)
      .then(take)
      .catch((e) => setError(message(e)));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [company?.code, company?.layout]);

  useEffect(() => {
    setNote("");
    load();
  }, [load]);

  const send = async (what: string, path: string, body: BodyInit, type: string) => {
    if (!company) return;
    setBusy(what);
    setError("");
    setNote("");
    try {
      const saved = await api<Saved>(`${path}${path.includes("?") ? "&" : "?"}company=${encodeURIComponent(company.code)}`, {
        method: "PUT",
        body,
        headers: { "Content-Type": type },
      });
      take(saved);
      setNote(saved.backup ? t("layout.savedBackup", { file: saved.backup }) : t("layout.saved"));
    } catch (e) {
      setError(message(e));
    } finally {
      setBusy("");
    }
  };

  const changes = info ? changedTexts(info.texts, texts) : {};
  const pending = Object.keys(changes).length;

  const companiesLink = <Link href="/invoices/companies/">{t("nav.companies")}</Link>;
  const withLink = (sentence: string) => {
    const [before, after = ""] = sentence.split("{link}");
    return (
      <>
        {before}
        {companiesLink}
        {after}
      </>
    );
  };

  if (code === null) return <p className="muted">{t("company.reading")}</p>;
  const heading = (
    <PageHeading
      eyebrow={t("nav.section")}
      title={company ? t("layout.title", { company: company.name || company.code }) : t("layout.titlePlain")}
      description={t("layout.description")}
      actions={
        info &&
        company && (
          <>
            <a className="button secondary" href={`/api/invoices/layout/file?company=${encodeURIComponent(company.code)}`} download>
              <Download size={15} /> {t("layout.download")}
            </a>
            {!ro && (
              <>
                <button className="button secondary" disabled={!!busy} onClick={() => upload.current?.click()}>
                  <Upload size={15} /> {busy === "file" ? t("layout.uploading") : t("layout.upload")}
                </button>
                <input
                  ref={upload}
                  type="file"
                  className="sr-only"
                  aria-label={t("layout.uploadLabel")}
                  accept=".docx,application/vnd.openxmlformats-officedocument.wordprocessingml.document"
                  onChange={(e) => {
                    const file = e.target.files?.[0];
                    e.target.value = "";
                    if (file) void send("file", "/invoices/layout/file", file, "application/octet-stream");
                  }}
                />
                <button
                  className="button primary"
                  disabled={!pending || !!busy}
                  onClick={() => void send("texts", "/invoices/layout/texts", JSON.stringify(changes), "application/json")}
                >
                  {busy === "texts"
                    ? t("common.saving")
                    : pending
                      ? pending === 1
                        ? t("layout.saveText")
                        : t("layout.saveTexts", { count: pending })
                      : t("common.saved")}
                </button>
              </>
            )}
          </>
        )
      }
    />
  );

  if (!company)
    return (
      <>
        {heading}
        {list?.restricted ? <Notice kind="info">{t("list.noCompany")}</Notice> : <Notice kind="warn">{withLink(t("layout.unassigned"))}</Notice>}
      </>
    );
  if (!company.layout)
    return (
      <>
        {heading}
        <Notice kind="warn">{withLink(t("layout.generic", { company: company.name || company.code }))}</Notice>
      </>
    );

  return (
    <>
      {heading}
      {error && <Notice kind="error">{error}</Notice>}
      {note && <Notice kind="ok">{note}</Notice>}
      {!info && !error && <p className="muted">{t("layout.reading")}</p>}
      {info && info.unsupported.length > 0 && <Notice kind="error">{t("layout.unsupported", { parts: info.unsupported.join("; ") })}</Notice>}
      {info && (
        <>
          <section className="panel editor-panel" aria-labelledby="images-heading">
            <h2 id="images-heading">{t("layout.images")}</h2>
            {info.images.length === 0 && <p className="muted">{t("layout.noImages")}</p>}
            <div className="layout-images">
              {info.images.map((img) => (
                <figure key={img.id} className="layout-image">
                  <div className="layout-image-frame">
                    <img
                      src={`/api/invoices/layout/image?company=${encodeURIComponent(company.code)}&id=${encodeURIComponent(img.id)}&v=${stamp}`}
                      alt={t("layout.image", { part: partLabel(img.part), id: img.id })}
                    />
                  </div>
                  <figcaption>
                    <span>
                      {partLabel(img.part)} · {img.contentType.replace("image/", "").toUpperCase()} · {sizeLabel(img.bytes)}
                    </span>
                    {!ro && (
                      <label className="button secondary small">
                        <ImageUp size={14} /> {busy === img.id ? t("layout.replacing") : t("layout.replace")}
                        <input
                          type="file"
                          className="sr-only"
                          accept="image/png,image/jpeg"
                          disabled={!!busy}
                          onChange={(e) => {
                            const file = e.target.files?.[0];
                            e.target.value = "";
                            if (file) void send(img.id, `/invoices/layout/image?id=${encodeURIComponent(img.id)}`, file, "application/octet-stream");
                          }}
                        />
                      </label>
                    )}
                  </figcaption>
                </figure>
              ))}
            </div>
            <p className="muted small">{t("layout.imageHint")}</p>
          </section>

          <section className="panel editor-panel" aria-labelledby="texts-heading">
            <h2 id="texts-heading">{t("layout.texts")}</h2>
            {Object.entries(Object.groupBy(info.texts, (x) => x.part)).map(([part, list]) => (
              <div key={part} className="layout-texts">
                <h3 className="company-sub">{partLabel(part)}</h3>
                {list!.map((x) => (
                  <input
                    key={x.id}
                    aria-label={t("layout.text", { part: partLabel(part), id: x.id })}
                    value={texts[x.id] ?? ""}
                    readOnly={ro}
                    className={texts[x.id] !== x.text ? "changed" : undefined}
                    onChange={(e) => setTexts((y) => ({ ...y, [x.id]: e.target.value }))}
                  />
                ))}
              </div>
            ))}
          </section>

          <section className="panel editor-panel" aria-labelledby="fields-heading">
            <h2 id="fields-heading">{t("layout.fields")}</h2>
            <p className="muted small">{t("layout.fieldsHint", { file: info.file })}</p>
            <div className="layout-fields">
              {info.placeholders.map((p) => (
                <code key={p}>{p}</code>
              ))}
            </div>
          </section>
        </>
      )}
    </>
  );
}