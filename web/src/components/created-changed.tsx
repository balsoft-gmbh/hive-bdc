"use client";
import Link from "next/link";
import { Fragment } from "react";
import { FileSpreadsheet } from "lucide-react";
import { useT } from "@/components/i18n";
import { recordTime, uploadLink, userName } from "@/lib/p2pluslogic";

type Moment = { by?: string | null; at?: string | null };

/** A table cell with the time and below it the user; the whole sign-in name is in the tooltip. */
export function WhoWhen({ by, at }: Moment) {
  if (!at && !by) return null;
  return (
    <span className="who-when">
      {recordTime(at)}
      {by && <small title={by}>{userName(by)}</small>}
    </span>
  );
}

/** The Excel file an invoice came from; opens all invoices of that upload. `short` leaves out the ending .xlsx, for a narrow column. */
export function ExcelOrigin({ id, name, short = false }: { id: number; name: string; short?: boolean }) {
  const { t } = useT();
  const parts = (short ? name.replace(/\.xls[xm]?$/i, "") : name).split(/(?<=_)/);
  return (
    <Link className="excel-origin" href={uploadLink(id)} title={`${name}: ${t("upload.show")}`}>
      <FileSpreadsheet size={13} aria-hidden="true" />
      <span>
        {parts.map((part, i) => (
          <Fragment key={i}>
            {part}
            <wbr />
          </Fragment>
        ))}
      </span>
    </Link>
  );
}

/** The line under an invoice's title: created, changed and the Excel row it came from. */
export function RecordLine({
  created,
  changed,
  excel,
}: {
  created: Moment;
  changed?: Moment;
  excel?: { id: number; name: string; row: number } | null;
}) {
  const { t } = useT();
  const said = (key: "created" | "changed", { by, at }: Moment) => {
    const when = recordTime(at);
    if (!by) return when && t(`record.${key}At`, { when });
    return when ? t(`record.${key}`, { when, who: by }) : t(`record.${key}By`, { who: by });
  };
  const parts = [said("created", created), changed ? said("changed", changed) : ""].filter(Boolean);
  return (
    <p className="record-line">
      {parts.map((text) => (
        <span key={text}>{text}</span>
      ))}
      {excel && (
        <span className="record-excel">
          <ExcelOrigin id={excel.id} name={excel.name} /> {t("import.row", { row: excel.row })}
        </span>
      )}
    </p>
  );
}