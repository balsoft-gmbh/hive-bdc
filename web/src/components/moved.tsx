"use client";
import { useRouter } from "next/navigation";
import { useEffect } from "react";

/** A page that moved: the browser goes on to the new path with the same query (bookmarks from before /invoices/). */
export function Moved({ to }: { to: string }) {
  const router = useRouter();
  useEffect(() => {
    router.replace(to + window.location.search);
  }, [router, to]);
  return null;
}
