"use client";
import { useEffect, useRef, useState } from "react";
import { Download, LoaderCircle, Paperclip, Trash2 } from "lucide-react";
import { Bt } from "@/components/bt-fields";
import { useT } from "@/components/i18n";
import { api, ApiError } from "@/lib/api";
import { ATTACHMENT_LIMIT, ATTACHMENT_TYPES, attachmentUrl, shownAs, sizeLabel, type DraftAttachment } from "@/lib/p2pluslogic";
import { Notice } from "./notice";

type Props = {
  /** The invoice the files belong to: "no=..." for a P2Plus invoice, "id=..." for one made in Hive BDC. */
  owner: string;
  files: DraftAttachment[];
  canChange: boolean;
  /** Opens the preview on a file. */
  onShow: (id: string) => void;
  /** Gets a change, not a list: an upload ends while the clerk goes on typing, and neither may undo the other. */
  onChange: (change: (files: DraftAttachment[]) => DraftAttachment[]) => void;
};

/** The files an invoice takes along in its e-invoice. An upload belongs to the invoice once the draft is saved. */
export function InvoiceAttachments({ owner, files, canChange, onShow, onChange }: Props) {
  const { t, error: message } = useT();
  const input = useRef<HTMLInputElement>(null);
  const [over, setOver] = useState(false);
  const [uploading, setUploading] = useState("");
  const [errors, setErrors] = useState<string[]>([]);
  const queue = useRef(Promise.resolve());
  const latest = useRef(files);
  latest.current = files;

  // A file dropped beside the area would replace the page and lose what is typed.
  useEffect(() => {
    if (!canChange) return;
    const stay = (e: DragEvent) => {
      if (e.defaultPrevented || !e.dataTransfer?.types.includes("Files")) return;
      e.preventDefault();
      e.dataTransfer.dropEffect = "none";
    };
    window.addEventListener("dragover", stay);
    window.addEventListener("drop", stay);
    return () => {
      window.removeEventListener("dragover", stay);
      window.removeEventListener("drop", stay);
    };
  }, [canChange]);

  const used = (list: DraftAttachment[]) => list.reduce((sum, f) => sum + f.size, 0);

  const upload = async (file: File) => {
    const tooLarge = t("attach.tooLarge", { name: file.name, max: sizeLabel(ATTACHMENT_LIMIT) });
    if (used(latest.current) + file.size > ATTACHMENT_LIMIT) {
      setErrors((all) => [...all, tooLarge]);
      return;
    }
    setUploading(file.name);
    try {
      const query = new URLSearchParams({ name: file.name, with: latest.current.map((f) => f.id).join(",") });
      const added = await api<DraftAttachment>(`/invoices/attachments?${owner}&${query}`, {
        method: "POST",
        body: file,
        headers: { "Content-Type": "application/octet-stream" },
      });
      latest.current = [...latest.current, added];
      onChange((list) => [...list, added]);
    } catch (e) {
      const text = e instanceof ApiError && e.status === 413 ? tooLarge : message(e);
      setErrors((all) => [...all, text]);
    } finally {
      setUploading("");
    }
  };

  // One after the other, so the service sees each file beside the ones before it.
  const add = (list: FileList | null) => {
    const chosen = Array.from(list ?? []);
    if (chosen.length === 0) return;
    setErrors([]);
    queue.current = queue.current.then(async () => {
      for (const file of chosen) await upload(file);
      if (input.current) input.current.value = "";
    });
  };

  if (!canChange && files.length === 0) return null;
  return (
    <section className="panel editor-panel" aria-label={t("attach.title")}>
      <h2>
        {t("attach.title")} <Bt term={["BT-122", "BT-125"]} />
      </h2>
      {canChange && (
        <div
          className={`drop-zone${over ? " over" : ""}`}
          onDragOver={(e) => {
            e.preventDefault();
            setOver(true);
          }}
          onDragLeave={(e) => {
            if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setOver(false);
          }}
          onDrop={(e) => {
            e.preventDefault();
            setOver(false);
            add(e.dataTransfer.files);
          }}
        >
          {uploading ? <LoaderCircle className="spin" size={18} strokeWidth={1.75} /> : <Paperclip size={18} strokeWidth={1.75} />}
          <span aria-live="polite">{uploading ? t("attach.uploading", { name: uploading }) : t("attach.drop")}</span>
          <button type="button" className="button secondary" onClick={() => input.current?.click()}>
            {t("attach.choose")}
          </button>
          <input
            ref={input}
            type="file"
            multiple
            accept={ATTACHMENT_TYPES}
            aria-label={t("attach.files")}
            className="sr-only"
            tabIndex={-1}
            onChange={(e) => add(e.target.files)}
          />
        </div>
      )}
      {errors.length > 0 && (
        <Notice kind="error">
          {errors.map((text, i) => (
            <div key={i}>{text}</div>
          ))}
        </Notice>
      )}
      {files.length > 0 && (
        <div className="table-scroll">
          <table className="editor-table attachments">
            <thead>
              <tr>
                <th>{t("attach.colFile")}</th>
                <th className="num">{t("attach.colSize")}</th>
                <th>
                  {t("attach.colDescription")} <Bt term="BT-123" />
                </th>
                {canChange && (
                  <th>
                    <span className="sr-only">{t("attach.colRemove")}</span>
                  </th>
                )}
              </tr>
            </thead>
            <tbody>
              {files.map((file) => (
                <tr key={file.id}>
                  <td className="static file-name">
                    <span className="file-links">
                      {shownAs(file) ? (
                        <a
                          href={attachmentUrl(owner, file, true)}
                          onClick={(e) => {
                            // With Ctrl, Cmd or Shift the link opens its own tab or window.
                            if (e.metaKey || e.ctrlKey || e.shiftKey) return;
                            e.preventDefault();
                            onShow(file.id);
                          }}
                        >
                          {file.name}
                        </a>
                      ) : (
                        <span>{file.name}</span>
                      )}
                      <a
                        className="icon-button"
                        href={attachmentUrl(owner, file)}
                        download={file.name}
                        aria-label={t("attach.download", { name: file.name })}
                        title={t("attach.download", { name: file.name })}
                      >
                        <Download size={14} aria-hidden="true" />
                      </a>
                    </span>
                  </td>
                  <td className="num nowrap static">{sizeLabel(file.size)}</td>
                  <td>
                    <input
                      aria-label={t("attach.descriptionOf", { name: file.name })}
                      value={file.description}
                      maxLength={200}
                      disabled={!canChange}
                      onChange={(e) => {
                        const description = e.target.value;
                        onChange((list) => list.map((f) => (f.id === file.id ? { ...f, description } : f)));
                      }}
                    />
                  </td>
                  {canChange && (
                    <td className="static">
                      <button
                        type="button"
                        className="icon-button"
                        aria-label={t("attach.remove", { name: file.name })}
                        onClick={() => onChange((list) => list.filter((f) => f.id !== file.id))}
                      >
                        <Trash2 size={14} />
                      </button>
                    </td>
                  )}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      <p className="muted small">{t("attach.note", { used: sizeLabel(used(files)), max: sizeLabel(ATTACHMENT_LIMIT) })}</p>
    </section>
  );
}