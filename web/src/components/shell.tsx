"use client";
import Link from "next/link";
import { usePathname, useRouter } from "next/navigation";
import { useEffect, useState, type ComponentType } from "react";
import {
  Building2,
  Cable,
  ChevronRight,
  ChevronsUpDown,
  FileInput,
  FileText,
  FileOutput,
  History,
  LayoutTemplate,
  LayoutDashboard,
  LoaderCircle,
  LogOut,
  UserCog,
  UsersRound,
  Menu,
  Moon,
  ServerCog,
  Sun,
} from "lucide-react";
import { Menu as FluentMenu, MenuDivider, MenuItemLink, MenuList, MenuPopover, MenuTrigger } from "@fluentui/react-components";
import { type MessageKey } from "@/i18n";
import { useSettings, useT } from "./i18n";
import { chooseStartCompany } from "./p2plus-company";
import { initials, licenceLine, managesUsers, topRole } from "@/lib/logic";
import { updateBadge } from "@/lib/updatelogic";
import { BrandLogo } from "./brand-logo";
import { featuresOf, isEditorPath, isSetupPath, useConsole, type Features } from "./console-context";
import { useCrumbLevels } from "./crumbs";
import { CompanyAnnouncer, CompanyBadge, CompanyPicker } from "./p2plus-company";

// The CRM shell (balsoft-crm crm-workspace.tsx, as the Hive ERP copies it): sidebar with the brand, the instance card,
// the navigation and the account control; top bar with breadcrumb, the instance state and the theme switch. The
// logo and the name "Hive BDC" are one link to the Overview. One menu for the instance pages and
// the invoices (design 2026-12-06-one-console-with-invoices.md); each page shows when its feature is there.

type Icon = ComponentType<{ size?: number; strokeWidth?: number; className?: string }>;
type Page = { href: string; label: MessageKey; sub?: MessageKey; icon: Icon; feature: keyof Features | "any"; admin?: boolean };

export const PAGES: { label: MessageKey; pages: Page[] }[] = [
  {
    label: "nav.work",
    pages: [
      { href: "/", label: "nav.overview", icon: LayoutDashboard, feature: "instance" },
      { href: "/invoices/", label: "nav.invoices", icon: FileText, feature: "invoices" },
      { href: "/history/", label: "nav.history", icon: History, feature: "any" },
    ],
  },
  {
    label: "nav.setUp",
    pages: [
      { href: "/outbound/", label: "nav.outbound", sub: "nav.outboundSub", icon: FileOutput, feature: "instance" },
      { href: "/inbound-flows/", label: "nav.inbound", sub: "nav.inboundSub", icon: FileInput, feature: "instance" },
      { href: "/connections/", label: "nav.connections", icon: Cable, feature: "instance" },
      { href: "/invoices/companies/", label: "nav.companies", icon: Building2, feature: "invoices" },
      { href: "/invoices/layout/", label: "nav.layout", icon: LayoutTemplate, feature: "invoices" },
      { href: "/users/", label: "nav.users", icon: UsersRound, feature: "instance", admin: true },
      { href: "/service/", label: "nav.service", icon: ServerCog, feature: "instance" },
    ],
  },
];

/** Whether this host has the page; the history is there with the service, the invoices or both. */
export const hasPage = (page: Page, features: Features) => (page.feature === "any" ? features.instance || features.invoices : features[page.feature]);

const ICON = { size: 18, strokeWidth: 1.75 };

/** The page a path belongs to, the longest match first: "/invoices/own/" belongs to Invoices, "/invoices/layout/" to Layout. */
export function pageOf(pathname: string): Page | undefined {
  const path = (pathname.endsWith("/") ? pathname : `${pathname}/`).replace(/^\/p2plus\//, "/invoices/");
  if (path.startsWith(ACCOUNT_PAGE.href)) return ACCOUNT_PAGE;
  const all = PAGES.flatMap((g) => g.pages).sort((a, b) => b.href.length - a.href.length);
  return all.find((p) => p.href !== "/" && path.startsWith(p.href)) ?? all.find((p) => p.href === "/" && path === "/");
}

export function instanceName() {
  return typeof window === "undefined" ? "" : window.location.hostname.split(".")[0];
}

/** The theme switch of the top bar: it saves the other theme as the user's setting. */
function useTheme() {
  const { shownTheme, setTheme } = useSettings();
  const dark = shownTheme === "dark";
  return { dark, toggle: () => setTheme(dark ? "light" : "dark") };
}

/** My settings: reached from the account menu, not from the navigation. */
const ACCOUNT_PAGE: Page = { href: "/account/", label: "settings.title", icon: UserCog, feature: "instance" };

/**
 * The page the console opens on, once per browser tab: the user's start page when the console was opened on its home and
 * this host has that page; else nothing (case 7). The start company is chosen at the same moment.
 */
export function startTarget(startPage: string | undefined, pathname: string, home: string, features: Features): string | null {
  if (!startPage || pathname !== home || startPage === home) return null;
  const page = PAGES.flatMap((g) => g.pages).find((p) => p.href === startPage);
  return page && hasPage(page, features) ? startPage : null;
}

function Brand({ home = "/" }: { home?: string }) {
  return (
    <Link href={home} className="brand" aria-label="Hive BDC, back to the overview" title="Back to the overview">
      <BrandLogo />
      <span>Hive BDC</span>
    </Link>
  );
}

function AccountMenu({ placement }: { placement: "sidebar" | "topbar" }) {
  const { me } = useConsole();
  const { t } = useT();
  // The console of this machine says how the user came in; the Azure host signs in through App Service.
  const local = me?.signIn !== undefined;
  const role = !me
    ? t("account.connecting")
    : me.signIn === "local"
      ? t("account.local")
      : topRole(me.roles) || (me.roles.length ? t("account.roles", { count: me.roles.length }) : t("account.noRole"));
  const signOut = local ? (me?.signIn === "entra" ? "/signout" : null) : "/.auth/logout";
  return (
    <FluentMenu positioning={placement === "sidebar" ? "above-start" : "below-end"}>
      <MenuTrigger disableButtonEnhancement>
        <button className={placement === "sidebar" ? "sidebar-account" : "avatar-button"} aria-label={t("account.menu")} title={me?.user ?? me?.name}>
          <span className={`avatar gold${placement === "topbar" ? " small" : ""}`}>{me ? initials(me.name) : "B"}</span>
          {placement === "sidebar" && (
            <>
              <span className="sidebar-account-text">
                <strong>{me?.name ?? "Hive BDC"}</strong>
                <small>{role}</small>
              </span>
              <ChevronsUpDown size={15} />
            </>
          )}
        </button>
      </MenuTrigger>
      <MenuPopover>
        <MenuList>
          <MenuItemLink href="/account/" icon={<UserCog size={16} />}>
            {t("settings.title")}
          </MenuItemLink>
          {signOut && <MenuDivider />}
          {signOut && (
            <MenuItemLink href={signOut} icon={<LogOut size={16} />}>
              {t("account.signOut")}
            </MenuItemLink>
          )}
        </MenuList>
      </MenuPopover>
    </FluentMenu>
  );
}

function InstanceState() {
  const { status, config } = useConsole();
  const { t } = useT();
  if (!status) return null;
  const running = Boolean(status.running);
  const paused = running && Boolean(config?.paused);
  const licence = licenceLine(status.license);
  const text = paused ? t(config?.setupOpen ? "state.pausedSetup" : "state.paused") : t(running ? "state.running" : "state.stopped");
  return (
    <span className={`instance-state${running && !paused ? "" : " off"}`} title={licence.text}>
      <span className="dot" aria-hidden="true" />
      <span className="state-text">{text}</span>
    </span>
  );
}

/** Hive BDC > the page > the levels the page sets; every level but the last is a link (design version 2, V4). */
function Breadcrumb({ page, home }: { page: Page | undefined; home: string }) {
  const levels = useCrumbLevels();
  const { t } = useT();
  const title = page ? t(page.label) : t("nav.notFound");
  return (
    <nav className="breadcrumb" aria-label={t("nav.breadcrumb")}>
      <Link href={home}>Hive BDC</Link> <ChevronRight size={14} />
      {levels.length === 0 || !page ? (
        <strong aria-current="page">{title}</strong>
      ) : (
        <>
          <Link href={page.href}>{title}</Link>
          {levels.map((level, i) => (
            <span key={`${level.label}-${i}`} className="crumb-level">
              <ChevronRight size={14} />
              {i < levels.length - 1 && level.href ? (
                <Link href={level.href}>{level.label}</Link>
              ) : (
                <strong aria-current="page">{level.label}</strong>
              )}
            </span>
          ))}
        </>
      )}
    </nav>
  );
}

function Loading() {
  return (
    <div className="loading-state">
      <LoaderCircle className="spin" size={26} />
      <h2>Opening Hive BDC</h2>
      <p>Reading the state of this instance.</p>
    </div>
  );
}

function ErrorBanner() {
  const { error, refresh } = useConsole();
  if (!error) return null;
  return (
    <div className="error-banner" role="alert">
      <span>{error}</span>
      <button className="button secondary" onClick={() => void refresh()}>
        Reload
      </button>
    </div>
  );
}

export function Shell({ children }: { children: React.ReactNode }) {
  const pathname = usePathname();
  const { me, status, updates, loaded } = useConsole();
  const { t } = useT();
  const { dark, toggle } = useTheme();
  const [mobileMenu, setMobileMenu] = useState(false);
  const [compact, setCompact] = useState(false);
  const [instance, setInstance] = useState("");
  useEffect(() => {
    setInstance(instanceName());
    const query = matchMedia("(max-width: 960px)");
    const sync = () => setCompact(query.matches);
    sync();
    query.addEventListener("change", sync);
    return () => query.removeEventListener("change", sync);
  }, []);
  useEffect(() => setMobileMenu(false), [pathname]);
  const features = featuresOf(me);
  const home = features.instance ? "/" : "/invoices/";
  const router = useRouter();
  const { settings, serverRead } = useSettings();
  useEffect(() => {
    if (!me || !serverRead) return;
    try {
      if (sessionStorage.getItem("hivebdc.started")) return;
      sessionStorage.setItem("hivebdc.started", "1");
    } catch {
      return;
    }
    if (settings.startCompany && features.invoices) chooseStartCompany(settings.startCompany);
    const target = startTarget(settings.startPage, pathname, home, features);
    if (target) router.replace(target);
    // once per tab, when /me and the server's settings are there
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [me, serverRead]);

  const themeButton = (
    <button className="icon-button" aria-label={dark ? "Switch to light theme" : "Switch to dark theme"} onClick={toggle}>
      {dark ? <Sun size={19} /> : <Moon size={19} />}
    </button>
  );

  // The set-up assistant takes the whole screen: brand, account and the assistant, no navigation (failure case 9).
  if (isSetupPath(pathname)) {
    return (
      <div className="setup-screen">
        <header className="setup-topbar">
          <Brand />
          <div className="topbar-right">
            <InstanceState />
            {themeButton}
            <AccountMenu placement="topbar" />
          </div>
        </header>
        <main id="main-content" className="setup-main">
          <ErrorBanner />
          {loaded && me ? children : <Loading />}
        </main>
      </div>
    );
  }

  const page = pageOf(pathname);
  const invoicePage = isEditorPath(pathname);
  const badge = updateBadge(updates);
  // One card in the sidebar: the company the user works in on every page; the server only where there are no
  // invoices (Azure). On the server itself the host is 127.0.0.1, which names nothing.
  const serverName = /^(127|localhost|\[::1\])$/.test(instance) || instance === "" ? t("nav.thisServer") : instance;
  const holder = status?.license?.customer as string | undefined;
  const groups = PAGES.map((g) => ({ ...g, pages: g.pages.filter((p) => me && hasPage(p, features) && (!p.admin || managesUsers(me))) })).filter(
    (g) => g.pages.length > 0,
  );
  return (
    <div className="workspace">
      <a className="skip-link" href="#main-content">
        {t("nav.skip")}
      </a>
      {mobileMenu && <button className="sidebar-backdrop" aria-label={t("nav.close")} onClick={() => setMobileMenu(false)} />}
      <aside className={`sidebar ${mobileMenu ? "mobile-open" : ""}`} inert={compact && !mobileMenu} aria-hidden={compact && !mobileMenu}>
        <Brand home={home} />
        {features.invoices ? (
          <CompanyPicker onNavigate={() => setMobileMenu(false)} />
        ) : (
          features.instance && (
            <div className="instance-card" title={holder ? `${holder} · ${serverName}` : serverName}>
              <span className="instance-mark">
                <ServerCog {...ICON} />
              </span>
              <span className="instance-text">
                <strong>{holder || "Hive BDC"}</strong>
                <span>{serverName}</span>
              </span>
            </div>
          )
        )}
        <nav aria-label={t("nav.main")}>
          {groups.map((group) => (
            <div className="nav-group" key={group.label}>
              <div className="nav-label">{t(group.label)}</div>
              {group.pages.map((p) => {
                const current = page?.href === p.href;
                return (
                  <Link key={p.href} href={p.href} className={`nav-link${current ? " active" : ""}`} aria-current={current ? "page" : undefined}>
                    <span className="nav-icon">
                      <p.icon {...ICON} />
                    </span>
                    <span className="nav-text">
                      <span>{t(p.label)}</span>
                      {p.sub && <small>{t(p.sub)}</small>}
                    </span>
                    {p.href === "/service/" && badge ? (
                      <span className="nav-count update-count" title={t("nav.update")}>
                        {badge}
                        <span className="sr-only"> {t("nav.update")}</span>
                      </span>
                    ) : null}
                  </Link>
                );
              })}
            </div>
          ))}
        </nav>
        <div className="sidebar-bottom">
          <AccountMenu placement="sidebar" />
        </div>
      </aside>
      <div className="main-shell" inert={compact && mobileMenu}>
        <header className="topbar">
          <div className="topbar-left">
            <button className="icon-button mobile-toggle" aria-label={t("nav.open")} onClick={() => setMobileMenu(true)}>
              <Menu size={20} />
            </button>
            <Breadcrumb page={page} home={home} />
          </div>
          <div className="topbar-center">
            {features.invoices && <CompanyBadge />}
            {features.invoices && <CompanyAnnouncer />}
          </div>
          <div className="topbar-right">
            {features.instance && <InstanceState />}
            {themeButton}
            <AccountMenu placement="topbar" />
          </div>
        </header>
        <main id="main-content" tabIndex={-1} className={invoicePage ? "editor-main" : undefined}>
          <ErrorBanner />
          {loaded && me ? children : <Loading />}
        </main>
      </div>
    </div>
  );
}