"use client";
import { type CSSProperties, useEffect, useState } from "react";
import {
  Menu as FluentMenu,
  MenuDivider,
  MenuItemLink,
  MenuItemRadio,
  MenuList,
  MenuPopover,
  MenuTrigger,
} from "@fluentui/react-components";
import { Building2, ChevronRight, Settings2 } from "lucide-react";
import { api } from "@/lib/api";
import {
  inkOn,
  isCompanyColor,
  offersUnassigned,
  selectedCompany,
  UNASSIGNED,
  type CompanyList,
  type EditorMe,
} from "@/lib/p2pluslogic";
import { useT } from "./i18n";

// The invoice editor's company picker, as in Hive ERP: the invoice list and the Layout page follow the company chosen
// here; "Unassigned" lists the P2Plus invoices no company claims, and is there only while a company has the P2Plus
// connector. The choice is kept per browser.

const KEY = "hivebdc-p2plus-company";
const EVENT = "hivebdc-p2plus-company";
// Fluent's checked values need a non-empty value; Unassigned is "" everywhere else.
const UNASSIGNED_ITEM = "__unassigned";

function stored() {
  try {
    return localStorage.getItem(KEY);
  } catch {
    return null;
  }
}

/** The company list (null while loading) and the chosen company; every switcher and page on the screen stays in step. */
export function useCompany() {
  const [list, setList] = useState<CompanyList | null>(null);
  const [code, setCode] = useState<string | null>(null);
  const [error, setError] = useState("");

  useEffect(() => {
    let live = true;
    const load = () =>
      api<CompanyList>("/invoices/companies")
        .then((l) => {
          if (!live) return;
          setList(l);
          const chosen = selectedCompany(stored(), l.companies);
          setCode(
            chosen === UNASSIGNED &&
              !offersUnassigned(l) &&
              l.companies.length > 0
              ? l.companies[0].code
              : chosen,
          );
        })
        .catch((e: Error) => live && setError(e.message));
    void load();
    const changed = (e: Event) => {
      const detail = (e as CustomEvent<{ code: string; reload?: boolean }>)
        .detail;
      if (detail.reload) void load();
      else setCode(detail.code);
    };
    window.addEventListener(EVENT, changed);
    return () => {
      live = false;
      window.removeEventListener(EVENT, changed);
    };
  }, []);

  const choose = (next: string) => {
    try {
      localStorage.setItem(KEY, next);
    } catch {
      // storage can be blocked; the choice then lasts until the page reloads
    }
    window.dispatchEvent(new CustomEvent(EVENT, { detail: { code: next } }));
  };

  return { list, code, choose, error };
}

/** The company of the user's settings, chosen once when the console opens (design 2026-12-06-user-settings.md). */
export function chooseStartCompany(code: string) {
  try {
    localStorage.setItem(KEY, code);
  } catch {
    // storage can be blocked; the choice then lasts until the page reloads
  }
  window.dispatchEvent(new CustomEvent(EVENT, { detail: { code } }));
}

let meRequest: Promise<EditorMe | null> | null = null;

/** What the user may do (GET /invoices/me), asked once per page load; null while it loads or when the service is older. */
export function useEditorMe() {
  const [me, setMe] = useState<EditorMe | null>(null);
  useEffect(() => {
    let live = true;
    meRequest ??= api<EditorMe>("/invoices/me").catch(() => null);
    void meRequest.then((m) => live && setMe(m));
    return () => {
      live = false;
    };
  }, []);
  return me;
}

/** Tells every switcher on the screen that the company list changed (after the Companies page saved). */
export function reloadCompanies() {
  window.dispatchEvent(
    new CustomEvent(EVENT, { detail: { code: "", reload: true } }),
  );
}

/**
 * The company card at the top of the editor's sidebar, as Hive ERP's: mark, name and code; its menu lists the companies,
 * "Unassigned" for invoices no company claims, and "Manage companies".
 */
/** The company color as CSS variables for the header box and the company card; none: the console's gold. */
export function companyStyle(
  color: string | undefined,
): CSSProperties | undefined {
  if (!color || !isCompanyColor(color)) return undefined;
  return { "--company": color, "--company-ink": inkOn(color) } as CSSProperties;
}

function useFlash(code: string | null) {
  const [flash, setFlash] = useState(false);
  const [shownCode, setShownCode] = useState<string | null>(null);
  useEffect(() => {
    if (code === null) return;
    if (shownCode !== null && shownCode !== code) {
      setFlash(true);
      const timer = setTimeout(() => setFlash(false), 2400);
      setShownCode(code);
      return () => clearTimeout(timer);
    }
    setShownCode(code);
  }, [code, shownCode]);
  return flash;
}

export function CompanyPicker({ onNavigate }: { onNavigate?: () => void }) {
  const { list, code, choose } = useCompany();
  const { t } = useT();
  const flash = useFlash(code);
  const company = list?.companies.find((c) => c.code === code);
  const name =
    !list || code === null
      ? "Hive BDC"
      : company
        ? company.name || company.code
        : t(list.restricted ? "company.none" : "company.unassigned");
  const sub =
    !list || code === null
      ? t("company.editor")
      : company
        ? t("company.code", { code: company.code })
        : t(list.restricted ? "company.noneSub" : "company.unassignedSub");
  return (
    <FluentMenu
      positioning="below-start"
      checkedValues={{
        company:
          code === null ? [] : [code === UNASSIGNED ? UNASSIGNED_ITEM : code],
      }}
      onCheckedValueChange={(_, data) => {
        const value = data.checkedItems[0];
        if (value !== undefined)
          choose(value === UNASSIGNED_ITEM ? UNASSIGNED : value);
      }}
    >
      <MenuTrigger disableButtonEnhancement>
        <button
          type="button"
          className={`workspace-picker${flash ? " changed" : ""}`}
          style={companyStyle(company?.color)}
          aria-label={t("company.label", { name })}
          disabled={!list}
        >
          <div className="workspace-mark">
            {(company?.name || company?.code || (list ? "U" : "B"))
              .slice(0, 1)
              .toUpperCase()}
          </div>
          <div>
            <strong>{name}</strong>
            <span>{sub}</span>
          </div>
          <ChevronRight size={15} />
        </button>
      </MenuTrigger>
      <MenuPopover>
        <MenuList>
          {list?.companies.map((c) => (
            <MenuItemRadio key={c.code} name="company" value={c.code}>
              <span
                className="company-dot"
                style={companyStyle(c.color)}
                aria-hidden="true"
              />
              {c.name || c.code}
            </MenuItemRadio>
          ))}
          {list && offersUnassigned(list) && (
            <MenuItemRadio name="company" value={UNASSIGNED_ITEM}>
              {t("company.unassigned")}
            </MenuItemRadio>
          )}
          <MenuDivider />
          <MenuItemLink
            href="/invoices/companies/"
            icon={<Settings2 size={16} />}
            onClick={onNavigate}
          >
            {t("company.manage")}
          </MenuItemLink>
        </MenuList>
      </MenuPopover>
    </FluentMenu>
  );
}

/** The current company in the middle of the header, on every page: shown only, the company is chosen in the sidebar. */
export function CompanyBadge() {
  const { list, code } = useCompany();
  const { t } = useT();
  const flash = useFlash(code);
  if (!list || code === null) return null;
  const company = list.companies.find((c) => c.code === code);
  const name = company
    ? company.name || company.code
    : t(list.restricted ? "company.none" : "company.unassigned");
  return (
    <div
      className={`company-pill${flash ? " changed" : ""}`}
      style={companyStyle(company?.color)}
      role="group"
      aria-label={t("company.current", { name })}
    >
      <span className="company-pill-mark" aria-hidden="true">
        <Building2 size={16} />
      </span>
      <span className="company-pill-text">
        <small>{t("company.heading")}</small>
        <strong>{name}</strong>
      </span>
      {company && <span className="company-pill-code">{company.code}</span>}
    </div>
  );
}

/** Says the new company to a screen reader once it changes; the pill and the sidebar card show it on every page. */
export function CompanyAnnouncer() {
  const { list, code } = useCompany();
  const { t } = useT();
  const [said, setSaid] = useState("");
  const [last, setLast] = useState<string | null>(null);
  useEffect(() => {
    if (code === null || !list) return;
    if (last !== null && last !== code) {
      const c = list.companies.find((x) => x.code === code);
      setSaid(
        t("company.changed", {
          name: c
            ? c.name || c.code
            : t(list.restricted ? "company.none" : "company.unassigned"),
        }),
      );
    }
    setLast(code);
  }, [code, list, last, t]);
  return (
    <span className="sr-only" role="status" aria-live="polite">
      {said}
    </span>
  );
}