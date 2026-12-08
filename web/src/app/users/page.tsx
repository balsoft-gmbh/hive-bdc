"use client";
import { Suspense } from "react";
import { UsersPage } from "@/components/users-page";

export default function Users() {
  return (
    <Suspense fallback={null}>
      <UsersPage />
    </Suspense>
  );
}