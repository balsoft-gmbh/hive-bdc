"use client";
import { useSearchParams } from "next/navigation";
import { Suspense } from "react";
import { DocumentSteps, ImportHistory } from "@/components/import-history";

/** ?document= shows the steps of one document; ?source=, ?company= and ?search= open the list with that filter. */
function History() {
  const params = useSearchParams();
  const asked = (name: string) => params.get(name) ?? "";
  const document = asked("document");
  return document ? (
    <DocumentSteps key={params.toString()} id={document} company={asked("company")} />
  ) : (
    <ImportHistory key={params.toString()} search={asked("search")} source={asked("source")} company={asked("company")} />
  );
}

export default function HistoryPage() {
  return (
    <Suspense fallback={null}>
      <History />
    </Suspense>
  );
}