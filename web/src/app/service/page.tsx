"use client";
import { useSearchParams } from "next/navigation";
import { Suspense, useEffect, useState } from "react";
import { PageHeading } from "@/components/page-heading";
import { useConsole } from "@/components/console-context";
import { useCrumbs } from "@/components/crumbs";
import { ServiceLicence } from "@/components/service-licence";
import { ServiceLog } from "@/components/service-log";
import { ServiceStatus, type Identity } from "@/components/service-status";
import { SERVICE_TABS, ServiceTabs, tabOf } from "@/components/service-ui";
import { ServiceUpdates } from "@/components/service-updates";
import { SignInForm } from "@/components/setup-signin";
import { api } from "@/lib/api";
import { hostOf } from "@/lib/logic";
import { updateBadge, type UpdateView } from "@/lib/updatelogic";

// The Service page (design part 6, version 2): one page with the tabs Status, Licence, Updates, Technical log and, on
// Windows, Sign-in (the set-up step's form, design 2026-12-08-onboarding-wizard.md),
// chosen by ?tab= so a reload or a link (the Overview's licence card) opens the same tab.

function Heading() {
  return <PageHeading title="Service" description="Status, licence, updates and the log of this instance." />;
}

function ServicePage() {
  const params = useSearchParams();
  const tab = tabOf(params.get("tab"));
  const { updates, me } = useConsole();
  const windows = hostOf(me) !== "azure";
  const [identity, setIdentity] = useState<Identity | null>(null);
  const [identityError, setIdentityError] = useState("");
  const [identityAsked, setIdentityAsked] = useState(false);
  const [updateView, setUpdateView] = useState<UpdateView | null>(null);
  const needsIdentity = tab === "status" || tab === "licence";
  useCrumbs([{ label: SERVICE_TABS.find((t) => t.id === tab)?.title ?? "Status" }]);

  useEffect(() => {
    if (!needsIdentity || identityAsked) return;
    setIdentityAsked(true);
    api<Identity>("/setup/identity")
      .then((answer) => setIdentity(answer ?? {}))
      .catch((e: Error) => setIdentityError(e.message));
  }, [needsIdentity, identityAsked]);

  // On the Updates tab its own, newer answer counts; elsewhere the one the console read with the page.
  const count = updateBadge(tab === "updates" && updateView ? updateView : updates);

  return (
    <>
      <Heading />
      <ServiceTabs current={tab} count={count} signIn={windows} />
      {tab === "status" && <ServiceStatus identity={identity} identityLoading={!identity && !identityError} identityError={identityError} />}
      {tab === "licence" && <ServiceLicence identity={identity} />}
      {tab === "updates" && <ServiceUpdates onView={setUpdateView} />}
      {tab === "log" && <ServiceLog />}
      {tab === "signin" && windows && (
        <div className="setup-flow">
          <SignInForm returnTo="/service/?tab=signin" />
        </div>
      )}
    </>
  );
}

export default function Page() {
  return (
    <Suspense fallback={<Heading />}>
      <ServicePage />
    </Suspense>
  );
}