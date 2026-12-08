"use client";
import { useEffect, useState } from "react";
import { Menu as FluentMenu, MenuDivider, MenuItemLink, MenuItemRadio, MenuList, MenuPopover, MenuTrigger } from "@fluentui/react-components";
import { ChevronRight, Settings2 } from "lucide-react";
import { api } from "@/lib/api";
import { selectedCompany, UNASSIGNED, usesP2Plus, type CompanyList, type EditorMe } from "@/lib/p2pluslogic";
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
          setCode(chosen === UNASSIGNED && !usesP2Plus(l.companies) && l.companies.length > 0 ? l.companies[0].code : chosen);
        })
        .catch((e: Error) => live && setError(e.message));
    void load();
    const changed = (e: Event) => {
      const detail = (e as CustomEvent<{ code: string; reload?: boolean }>).detail;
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
  window.dispatchEvent(new CustomEvent(EVENT, { detail: { code: "", reload: true } }));
}

/**
 * The company card at the top of the editor's sidebar, as Hive ERP's: mark, name and code; its menu lists the companies,
 * "Unassigned" for invoices no company claims, and "Manage companies".
 */
export function CompanyPicker({ onNavigate }: { onNavigate?: () => void }) {
  const { list, code, choose } = useCompany();
  const { t } = useT();
  const company = list?.companies.find((c) => c.code === code);
  const name = !list || code === null ? "Hive BDC" : company ? company.name || company.code : t("company.unassigned");
  const sub = !list || code === null ? t("company.editor") : company ? t("company.code", { code: company.code }) : t("company.unassignedSub");
  return (
    <FluentMenu
      positioning="below-start"
      checkedValues={{ company: code === null ? [] : [code === UNASSIGNED ? UNASSIGNED_ITEM : code] }}
      onCheckedValueChange={(_, data) => {
        const value = data.checkedItems[0];
        if (value !== undefined) choose(value === UNASSIGNED_ITEM ? UNASSIGNED : value);
      }}
    >
      <MenuTrigger disableButtonEnhancement>
        <button type="button" className="workspace-picker" aria-label={t("company.label", { name })} disabled={!list}>
          <div className="workspace-mark">{(company?.name || company?.code || (list ? "U" : "B")).slice(0, 1).toUpperCase()}</div>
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
              {c.name || c.code}
            </MenuItemRadio>
          ))}
          {list && usesP2Plus(list.companies) && (
            <MenuItemRadio name="company" value={UNASSIGNED_ITEM}>
              {t("company.unassigned")}
            </MenuItemRadio>
          )}
          <MenuDivider />
          <MenuItemLink href="/invoices/companies/" icon={<Settings2 size={16} />} onClick={onNavigate}>
            {t("company.manage")}
          </MenuItemLink>
        </MenuList>
      </MenuPopover>
    </FluentMenu>
  );
}
