/** DeskTime brand mark: simple inline wordmark, no external assets. */
export function BrandMark({ size = 28 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 32 32" aria-hidden>
      <rect width="32" height="32" rx="8" fill="var(--brand)" />
      <path
        fillRule="evenodd"
        d="M10 8h7c5 0 8 3.2 8 8s-3 8-8 8h-7V8zm4 4v8h3c2.5 0 4-1.6 4-4s-1.5-4-4-4h-3z"
        fill="var(--on-brand)"
      />
    </svg>
  );
}

export function Brand({ compact = false }: { compact?: boolean }) {
  return (
    <span className="flex items-center gap-2.5">
      <BrandMark />
      {!compact && (
        <span className="leading-none">
          <span className="block text-[15px] font-extrabold tracking-[0.04em]">DeskTime</span>
          <span className="mt-0.5 block text-[10px] font-medium uppercase tracking-[0.18em] text-muted">PC Monitor</span>
        </span>
      )}
    </span>
  );
}
