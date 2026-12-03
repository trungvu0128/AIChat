import { useId } from "react";

export const AI_NAME = "Nova";
export const AI_FULL_NAME = "Nova AI";

export default function BrandMark({ size = 34, className = "" }) {
  const id = useId().replace(/:/g, "");
  const bgId = `nova-bg-${id}`;
  const ringId = `nova-ring-${id}`;
  const coreId = `nova-core-${id}`;

  return (
    <span
      className={`brand-mark${className ? ` ${className}` : ""}`}
      style={{ width: size, height: size }}
      aria-hidden="true"
    >
      <svg viewBox="0 0 40 40" width={size} height={size} fill="none">
        <defs>
          <linearGradient id={bgId} x1="4" y1="2" x2="36" y2="38" gradientUnits="userSpaceOnUse">
            <stop offset="0%" stopColor="#1b2547" />
            <stop offset="55%" stopColor="#161b2e" />
            <stop offset="100%" stopColor="#11131b" />
          </linearGradient>
          <linearGradient id={ringId} x1="7" y1="8" x2="33" y2="32" gradientUnits="userSpaceOnUse">
            <stop offset="0%" stopColor="#60a5fa" />
            <stop offset="50%" stopColor="#6ad6fa" />
            <stop offset="100%" stopColor="#f4bd65" />
          </linearGradient>
          <linearGradient id={coreId} x1="14" y1="11" x2="26" y2="29" gradientUnits="userSpaceOnUse">
            <stop offset="0%" stopColor="#ffffff" />
            <stop offset="100%" stopColor="#cfe3ff" />
          </linearGradient>
        </defs>
        <rect x="1.5" y="1.5" width="37" height="37" rx="11" fill={`url(#${bgId})`} />
        <rect x="1.5" y="1.5" width="37" height="37" rx="11" stroke={`url(#${ringId})`} strokeOpacity="0.45" strokeWidth="1.2" />
        <ellipse
          cx="20"
          cy="20"
          rx="12.2"
          ry="5.6"
          transform="rotate(-28 20 20)"
          stroke={`url(#${ringId})`}
          strokeWidth="1.6"
          strokeOpacity="0.88"
        />
        <path
          d="M20 9.5C20.9 15.1 24.9 19.1 30.5 20C24.9 20.9 20.9 24.9 20 30.5C19.1 24.9 15.1 20.9 9.5 20C15.1 19.1 19.1 15.1 20 9.5Z"
          fill={`url(#${coreId})`}
        />
      </svg>
    </span>
  );
}
