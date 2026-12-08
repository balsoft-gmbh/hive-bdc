"use client";
import { useEffect, useMemo, useState, type DragEvent } from "react";
import { Check, GripVertical, LoaderCircle, Minus, Plus, Search, ShieldCheck, Undo2, UserPlus, X } from "lucide-react";
import { api, ApiError } from "@/lib/api";
import { boardChanges, boardOf, dropOnBoard, hostOf, initials, leaveRole, managesUsers, rolesOf, type RoleBoard } from "@/lib/logic";
import { useConsole } from "./console-context";
import { useT } from "./i18n";
import { Notice } from "./notice";
import { PageHeading } from "./page-heading";
import { ICON, Panel } from "./setup-parts";

type Person = { id: string; name: string; mail: string; roles: { role: string; assignment: string }[] };
type Answer = { mode: "entra" | "local"; needsConsent: boolean; consentUrl?: string; canEdit: boolean; itMustDo: boolean; roles: string[]; people: Person[] };
type Hit = { id: string; name: string; mail: string };

const roleKey = (role: string) => `role.${role}` as "role.Viewer";
const roleText = (role: string) => `role.${role}.text` as "role.Viewer.text";
const DRAG_ROLE = "application/x-hivebdc-role";
const ORDER = ["Administrator", "FinanceManager", "FinanceUser", "Viewer"];
const rank = (role: string) => (ORDER.includes(role) ? ORDER.indexOf(role) : ORDER.length);
/** What each role may do, as shown on a person; the service decides, this only explains it. */
const CAN: { key: "read" | "write" | "issue" | "admin"; roles: string[] }[] = [
  { key: "read", roles: ["Viewer", "FinanceUser", "FinanceManager", "Administrator"] },
  { key: "write", roles: ["FinanceUser", "FinanceManager", "Administrator"] },
  { key: "issue", roles: ["FinanceManager", "Administrator"] },
  { key: "admin", roles: ["Administrator"] },
];

/**
 * Users and roles (design 2026-12-08-onboarding-wizard.md): the people first; a click opens one person with their roles,
 * and roles are dragged onto the person (or onto a row in the list). Nothing changes until Save. With Entra sign-in the
 * page acts through Microsoft Graph with the Administrator's own token; without sign-in it edits the settings lists.
 */
export function UsersPage() {
  const { me } = useConsole();
  const { t } = useT();
  const [answer, setAnswer] = useState<Answer | null>(null);
  const [draft, setDraft] = useState<RoleBoard>({});
  const [known, setKnown] = useState<Record<string, Hit>>({});
  const [selected, setSelected] = useState<string | null>(null);
  const [filter, setFilter] = useState("");
  const [error, setError] = useState("");
  const [note, setNote] = useState("");
  const [saving, setSaving] = useState(false);
  const azure = hostOf(me) === "azure";

  const load = () =>
    api<Answer>("/users")
      .then((answered) => {
        const a = { ...answered, people: answered.people ?? [], roles: answered.roles ?? [] };
        setAnswer(a);
        setDraft(boardOf(a.people, a.roles));
        setKnown((k) => ({ ...k, ...Object.fromEntries(a.people.map((p) => [p.id, { id: p.id, name: p.name, mail: p.mail }])) }));
        setSelected((s) => s ?? a.people[0]?.id ?? null);
        setError("");
      })
      .catch((e: Error) => setError(e.message));

  useEffect(() => {
    if (!azure && managesUsers(me)) void load();
  }, [azure, me]);

  const saved = useMemo(() => (answer ? boardOf(answer.people, answer.roles) : {}), [answer]);
  const changes = useMemo(() => boardChanges(saved, draft), [saved, draft]);
  const count = changes.add.length + changes.remove.length;
  const editable = Boolean(answer?.canEdit) && !saving;

  useEffect(() => {
    if (count === 0) return;
    const warn = (e: BeforeUnloadEvent) => e.preventDefault();
    window.addEventListener("beforeunload", warn);
    return () => window.removeEventListener("beforeunload", warn);
  }, [count]);

  const give = (person: string, role: string) => {
    setNote("");
    setDraft((d) => dropOnBoard(d, person, null, role));
  };
  const take = (person: string, role: string) => {
    setNote("");
    setDraft((d) => leaveRole(d, person, role));
  };
  const addPerson = (hit: Hit) => {
    setKnown((k) => (k[hit.id] ? k : { ...k, [hit.id]: hit }));
    setSelected(hit.id);
  };

  const save = async () => {
    if (!answer) return;
    setSaving(true);
    setError("");
    setNote("");
    const local = answer.mode === "local";
    const failed: string[] = [];
    for (const { person, role } of changes.remove) {
      const assignment = answer.people.find((p) => p.id === person)?.roles.find((r) => r.role === role)?.assignment ?? "";
      const query = local ? `account=${encodeURIComponent(person)}&role=${encodeURIComponent(role)}` : `assignment=${encodeURIComponent(assignment)}`;
      await api(`/users/roles?${query}`, { method: "DELETE" }).catch((e) => failed.push(reason(e)));
    }
    for (const { person, role } of changes.add) {
      const body = local ? { account: person, role } : { principalId: person, role };
      await api("/users/roles", { method: "POST", body: JSON.stringify(body) }).catch((e) => failed.push(reason(e)));
    }
    await load();
    setSaving(false);
    if (failed.length) setError(t("users.saveFailed", { count: String(failed.length), text: failed[0] }));
    else setNote(t("users.saved"));
  };

  const reason = (e: unknown) => {
    const code = e instanceof ApiError ? (e.body as { code?: string } | null)?.code : "";
    return code === "directoryRefused" ? t("users.refused") : (e as Error).message;
  };

  const heading = <PageHeading title={t("users.title")} description={answer?.mode === "local" ? t("users.localLine") : t("users.line")} />;
  if (azure) {
    return (
      <>
        {heading}
        <Notice kind="info">{t("users.azure")}</Notice>
      </>
    );
  }
  if (!managesUsers(me)) {
    return (
      <>
        {heading}
        <Notice kind="info">{t("signIn.onlyAdmin")}</Notice>
      </>
    );
  }

  const roles = answer ? [...answer.roles].sort((a, b) => rank(a) - rank(b)) : [];
  const term = filter.trim().toLowerCase();
  const everyone = Object.values(known).sort((a, b) => a.name.localeCompare(b.name));
  const listed = everyone.filter((p) => !term || p.name.toLowerCase().includes(term) || p.mail.toLowerCase().includes(term));
  const person = selected ? known[selected] : undefined;

  return (
    <>
      {heading}
      {error && <Notice kind="error">{error}</Notice>}
      {note && <Notice kind="ok">{note}</Notice>}
      {!answer && !error && <p className="muted">{t("users.title")}</p>}
      {answer?.needsConsent && (
        <Panel id="consent-heading" title={t("users.consentTitle")} line={t("users.consentLine")}>
          <div className="setup-inline">
            <a className="button primary" href={answer.consentUrl}>
              <ShieldCheck {...ICON} />
              {t("users.consent")}
            </a>
          </div>
        </Panel>
      )}
      {answer && !answer.needsConsent && (
        <>
          {answer.itMustDo && <Notice kind="warn">{t("users.itMustDo")}</Notice>}
          <div className="users-layout">
            <section className="users-list panel" aria-labelledby="people-heading">
              <header className="users-list-head">
                <h2 id="people-heading">
                  {t("users.people")} <span className="role-count">{everyone.length}</span>
                </h2>
                <label className="role-finder-search">
                  <Search {...ICON} aria-hidden="true" />
                  <input type="search" aria-label={t("users.filter")} placeholder={t("users.filter")} value={filter} onChange={(e) => setFilter(e.target.value)} />
                </label>
              </header>
              <ul className="users-rows">
                {listed.map((p) => (
                  <UserRow
                    key={p.id}
                    person={p}
                    roles={rolesOf(draft, p.id)}
                    changed={changes.add.some((c) => c.person === p.id) || changes.remove.some((c) => c.person === p.id)}
                    selected={p.id === selected}
                    editable={editable}
                    onSelect={() => setSelected(p.id)}
                    onRole={(role) => give(p.id, role)}
                  />
                ))}
                {listed.length === 0 && <li className="role-empty">{t("users.nobody")}</li>}
              </ul>
              {answer.canEdit && <Finder local={answer.mode === "local"} disabled={!editable} known={known} onAdd={addPerson} />}
            </section>
            <div className="users-detail">
              {person ? (
                <PersonDetail
                  person={person}
                  roles={roles}
                  has={rolesOf(draft, person.id)}
                  added={changes.add.filter((c) => c.person === person.id).map((c) => c.role)}
                  removed={changes.remove.filter((c) => c.person === person.id).map((c) => c.role)}
                  local={answer.mode === "local"}
                  editable={editable}
                  onGive={(role) => give(person.id, role)}
                  onTake={(role) => take(person.id, role)}
                />
              ) : (
                <section className="panel users-pick">{t("users.pick")}</section>
              )}
            </div>
          </div>
          {answer.canEdit && (
            <div className={`role-save-bar${count ? " dirty" : ""}`} role="region" aria-label={t("users.saveRegion")}>
              <span>{count ? t("users.changes", { count: String(count) }) : t("common.noChanges")}</span>
              <div className="role-save-actions">
                <button type="button" className="button secondary" disabled={!count || saving} onClick={() => setDraft(saved)}>
                  {t("users.discard")}
                </button>
                <button type="button" className="button primary" disabled={!count || saving} onClick={() => void save()}>
                  {saving && <LoaderCircle className="spin" {...ICON} />}
                  {t("common.save")}
                </button>
              </div>
            </div>
          )}
        </>
      )}
    </>
  );
}

const roleFrom = (e: DragEvent) => (e.dataTransfer.types.includes(DRAG_ROLE) ? e.dataTransfer.getData(DRAG_ROLE) : "");

/** Drop handlers for a role dragged from the role list; `over` lights the target. */
function useRoleDrop(editable: boolean, onRole: (role: string) => void) {
  const [over, setOver] = useState(false);
  const accepts = (e: DragEvent) => editable && e.dataTransfer.types.includes(DRAG_ROLE);
  return {
    over,
    handlers: {
      onDragOver: (e: DragEvent) => {
        if (!accepts(e)) return;
        e.preventDefault();
        e.dataTransfer.dropEffect = "copy";
        setOver(true);
      },
      onDragLeave: () => setOver(false),
      onDrop: (e: DragEvent) => {
        setOver(false);
        if (!accepts(e)) return;
        e.preventDefault();
        const role = roleFrom(e);
        if (role) onRole(role);
      },
    },
  };
}

function UserRow(props: { person: Hit; roles: string[]; changed: boolean; selected: boolean; editable: boolean; onSelect: () => void; onRole: (role: string) => void }) {
  const { t } = useT();
  const { person, roles } = props;
  const { over, handlers } = useRoleDrop(props.editable, props.onRole);
  return (
    <li {...handlers} className={`user-row${props.selected ? " selected" : ""}${over ? " over" : ""}`}>
      <button type="button" aria-current={props.selected ? "true" : undefined} onClick={props.onSelect}>
        <span className="user-avatar" aria-hidden="true">
          {initials(person.name || person.id)}
        </span>
        <span className="person-text">
          <strong>{person.name}</strong>
          {person.mail && <small>{person.mail}</small>}
          <span className="user-row-roles">
            {roles.length ? roles.map((r) => <span key={r} className={`role-tag role-${r}`}>{t(roleKey(r))}</span>) : <span className="muted small">{t("users.noRole")}</span>}
          </span>
        </span>
        {props.changed && <span className="badge amber">{t("users.changed")}</span>}
      </button>
    </li>
  );
}

function PersonDetail(props: {
  person: Hit;
  roles: string[];
  has: string[];
  added: string[];
  removed: string[];
  local: boolean;
  editable: boolean;
  onGive: (role: string) => void;
  onTake: (role: string) => void;
}) {
  const { t } = useT();
  const { person, has, editable } = props;
  const { over, handlers } = useRoleDrop(editable, props.onGive);
  const free = props.roles.filter((r) => !has.includes(r));
  return (
    <section className="panel person-detail" aria-labelledby="person-heading">
      <header className="person-detail-head">
        <span className="user-avatar large" aria-hidden="true">
          {initials(person.name || person.id)}
        </span>
        <div>
          <h2 id="person-heading">{person.name}</h2>
          <p className="muted">{person.mail || person.id}</p>
          <p className="muted small">{props.local ? t("users.viaWindows") : t("users.viaEntra")}</p>
        </div>
      </header>

      <div className="person-detail-grid">
        <section aria-labelledby="has-heading">
          <h3 id="has-heading">{t("users.hasRoles", { person: person.name })}</h3>
          <ul {...handlers} className={`role-drop${over ? " over" : ""}`} aria-label={t("users.dropZone", { person: person.name })}>
            {has.map((r) => (
              <li key={r} className={`role-chip role-${r}${props.added.includes(r) ? " added" : ""}`}>
                <span>
                  <strong>{t(roleKey(r))}</strong>
                  {props.added.includes(r) && <span className="badge amber">{t("users.new")}</span>}
                </span>
                {editable && (
                  <button type="button" className="role-icon-button" aria-label={t("users.remove", { person: person.name, role: t(roleKey(r)) })} onClick={() => props.onTake(r)}>
                    <X {...ICON} />
                  </button>
                )}
              </li>
            ))}
            {props.removed.map((r) => (
              <li key={`gone-${r}`} className="role-chip removed">
                <span>
                  <strong>{t(roleKey(r))}</strong>
                  <small>{t("users.leavesOnSave")}</small>
                </span>
                {editable && (
                  <button type="button" className="role-icon-button" aria-label={t("users.undo", { person: t(roleKey(r)) })} onClick={() => props.onGive(r)}>
                    <Undo2 {...ICON} />
                  </button>
                )}
              </li>
            ))}
            {has.length === 0 && props.removed.length === 0 && <li className="role-empty">{editable ? t("users.dropRole") : t("users.noRole")}</li>}
          </ul>

          <h3 className="person-sub">{t("users.mayDo")}</h3>
          <ul className="person-can">
            {CAN.map((c) => {
              const yes = c.roles.some((r) => has.includes(r));
              return (
                <li key={c.key} className={yes ? "yes" : "no"}>
                  {yes ? <Check {...ICON} aria-hidden="true" /> : <Minus {...ICON} aria-hidden="true" />}
                  <span>{t(`users.can.${c.key}` as "users.can.read")}</span>
                  <span className="sr-only">{yes ? t("users.yes") : t("users.no")}</span>
                </li>
              );
            })}
          </ul>
        </section>

        {editable && (
          <section aria-labelledby="roles-heading" className="role-palette">
            <h3 id="roles-heading">{t("users.available")}</h3>
            <p className="muted small">{t("users.dragRoleTip")}</p>
            <ul>
              {free.map((r) => (
                <li
                  key={r}
                  className={`role-source role-${r}`}
                  draggable
                  onDragStart={(e) => {
                    e.dataTransfer.setData(DRAG_ROLE, r);
                    e.dataTransfer.effectAllowed = "copy";
                  }}
                >
                  <GripVertical className="person-grip" {...ICON} aria-hidden="true" />
                  <span className="person-text">
                    <strong>{t(roleKey(r))}</strong>
                    <small>{t(roleText(r))}</small>
                  </span>
                  <button type="button" className="role-icon-button" aria-label={t("users.give", { role: t(roleKey(r)), person: person.name })} onClick={() => props.onGive(r)}>
                    <Plus {...ICON} />
                  </button>
                </li>
              ))}
              {free.length === 0 && <li className="role-empty">{t("users.allRoles")}</li>}
            </ul>
          </section>
        )}
      </div>
    </section>
  );
}

function Finder({ local, disabled, known, onAdd }: { local: boolean; disabled: boolean; known: Record<string, Hit>; onAdd: (hit: Hit) => void }) {
  const { t } = useT();
  const [text, setText] = useState("");
  const [hits, setHits] = useState<Hit[] | null>(null);

  useEffect(() => {
    if (local || text.trim().length < 2) {
      setHits(null);
      return;
    }
    const timer = setTimeout(() => {
      api<Hit[]>(`/users/search?q=${encodeURIComponent(text.trim())}`)
        .then(setHits)
        .catch(() => setHits([]));
    }, 300);
    return () => clearTimeout(timer);
  }, [text, local]);

  const account = text.trim();
  const shown: Hit[] = (local ? (account ? [{ id: account, name: account, mail: "" }] : []) : hits ?? []).filter((h) => !known[h.id]);
  return (
    <div className="users-add" aria-labelledby="add-heading">
      <h3 id="add-heading">
        <UserPlus {...ICON} aria-hidden="true" /> {t("users.addPerson")}
      </h3>
      <label className="role-finder-search">
        <Search {...ICON} aria-hidden="true" />
        <input
          type="search"
          aria-label={local ? t("users.account") : t("users.search")}
          placeholder={local ? t("users.accountHint") : t("users.search")}
          value={text}
          disabled={disabled}
          onChange={(e) => setText(e.target.value)}
        />
      </label>
      {!local && text.trim().length > 0 && text.trim().length < 2 && <p className="muted small">{t("users.searchHint")}</p>}
      {!local && hits && hits.length === 0 && <p className="muted small">{t("users.noHit")}</p>}
      <ul className="users-hits">
        {shown.map((h) => (
          <li key={h.id}>
            <span className="person-text">
              <strong>{h.name}</strong>
              {h.mail && <small>{h.mail}</small>}
            </span>
            <button
              type="button"
              className="button secondary"
              aria-label={t("users.addThis", { person: h.name })}
              disabled={disabled}
              onClick={() => {
                onAdd(h);
                setText("");
                setHits(null);
              }}
            >
              <Plus {...ICON} /> {t("users.addShort")}
            </button>
          </li>
        ))}
      </ul>
    </div>
  );
}