"use client";
import { useSearchParams } from "next/navigation";
import { hostOf, setupProgress } from "@/lib/logic";
import { STEP, shownStep } from "@/app/setup/steps";
import { useConsole } from "./console-context";
import { CompaniesStep } from "./setup-companies";
import { DestinationStep } from "./setup-destinations";
import { LicenceStep } from "./setup-licence";
import { SignInStep } from "./setup-signin";
import { SourceStep } from "./setup-source";
import { TestRunStep } from "./setup-test-run";

/**
 * The first-run assistant (design 2026-12-08-onboarding-wizard.md): Licence, Sign-in, Where Hive BDC reads, Companies,
 * Where documents go, Test run, then Start. Only an Administrator acts; everyone else follows the steps read-only.
 */
export function SetupAssistant() {
  const params = useSearchParams();
  const { me, status, config } = useConsole();
  if (!me || !status || !config) return null;
  const progress = setupProgress(status, config, hostOf(me));
  const step = shownStep(params.get("step"), progress.open);
  const readOnly = !me.canChange;
  if (step === STEP.licence) return <LicenceStep key="1" progress={progress} readOnly={readOnly} />;
  if (step === STEP.signIn) return <SignInStep key="2" progress={progress} />;
  if (step === STEP.source) return <SourceStep key="3" progress={progress} readOnly={readOnly} />;
  if (step === STEP.companies) return <CompaniesStep key="4" progress={progress} readOnly={readOnly} />;
  if (step === STEP.destinations) {
    const type = params.get("type") ?? "";
    return <DestinationStep key={`5-${type}`} progress={progress} readOnly={readOnly} asked={type} />;
  }
  return <TestRunStep key="6" progress={progress} readOnly={readOnly} />;
}