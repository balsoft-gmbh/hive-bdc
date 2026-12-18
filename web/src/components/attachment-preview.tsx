"use client";
import { useEffect, useState } from "react";
import { Download } from "lucide-react";
import { useT } from "@/components/i18n";
import { Notice } from "@/components/notice";
import { attachmentUrl, shownAs, type DraftAttachment } from "@/lib/p2pluslogic";

type Props = {
  owner: string;
  files: DraftAttachment[];
  /** The id of the file to show; the first one when it is not (or no longer) there. */
  chosen: string;
  onChoose: (id: string) => void;
};

/** The attached files of an invoice, shown like its PDF. */
export function AttachmentPreview({ owner, files, chosen, onChoose }: Props) {
  const { t } = useT();
  const file = files.find((f) => f.id === chosen) ?? files[0];
  const as = shownAs(file);
  const url = attachmentUrl(owner, file, true);
  // A frame would show the service's refusal as raw text, so the answer is looked at first; only its head is read.
  const [found, setFound] = useState<{ url: string; ok: boolean } | null>(null);
  useEffect(() => {
    if (!as) return;
    const asked = new AbortController();
    let live = true;
    fetch(url, { credentials: "same-origin", headers: { "X-Requested-With": "XMLHttpRequest" }, signal: asked.signal })
      .then((r) => live && setFound({ url, ok: r.ok }))
      .catch(() => live && setFound({ url, ok: false }))
      .finally(() => asked.abort());
    return () => {
      live = false;
      asked.abort();
    };
  }, [as, url]);
  const answer = found?.url === url ? found : null;

  return (
    <section aria-label={t("attach.title")}>
      <div className="attachment-bar">
        {files.map((f) => (
          <button key={f.id} type="button" className="button secondary small" aria-pressed={f.id === file.id} onClick={() => onChoose(f.id)}>
            {f.name}
          </button>
        ))}
        <a className="button secondary small download" href={attachmentUrl(owner, file)} download={file.name}>
          <Download size={14} aria-hidden="true" /> {t("attach.download", { name: file.name })}
        </a>
      </div>
      {!as && <Notice kind="info">{t("attach.notShown", { name: file.name })}</Notice>}
      {as && answer?.ok === false && <Notice kind="error">{t("attach.gone", { name: file.name })}</Notice>}
      {as === "pdf" && answer?.ok && <iframe key={url} className="pdf-frame" title={file.name} src={url} />}
      {as === "picture" && answer?.ok && (
        <div className="picture-frame">
          {/* eslint-disable-next-line @next/next/no-img-element */}
          <img src={url} alt={file.description || file.name} />
        </div>
      )}
    </section>
  );
}
