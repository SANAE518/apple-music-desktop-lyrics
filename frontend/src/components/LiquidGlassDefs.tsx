import React from 'react';

/**
 * Shared SVG optical displacement filters for Apple Liquid Glass interactive controls & panels.
 * Supported natively by Edge WebView2 (Chromium) via CSS `backdrop-filter: url(#liquid-glass-...)`.
 * Never applied to the scrolling lyrics canvas to keep Low-Load GPU overhead near zero.
 */
export const LiquidGlassDefs: React.FC = () => (
  <svg
    aria-hidden="true"
    width="0"
    height="0"
    style={{ position: 'absolute', width: 0, height: 0, pointerEvents: 'none', overflow: 'hidden' }}
  >
    <defs>
      {/* Subtle liquid edge refraction + soft optical micro-turbulence for floating pills & bars */}
      <filter id="liquid-glass-pill" x="-10%" y="-10%" width="120%" height="120%" colorInterpolationFilters="sRGB">
        <feTurbulence
          type="fractalNoise"
          baseFrequency="0.012 0.025"
          numOctaves="2"
          seed="7"
          result="noise"
        />
        <feGaussianBlur in="noise" stdDeviation="3" result="softNoise" />
        <feDisplacementMap
          in="SourceGraphic"
          in2="softNoise"
          scale="8"
          xChannelSelector="R"
          yChannelSelector="G"
          result="refracted"
        />
        <feColorMatrix
          in="refracted"
          type="saturate"
          values="1.35"
        />
      </filter>

      {/* Deeper optical refraction lens for modal/settings glass sheets */}
      <filter id="liquid-glass-panel" x="-5%" y="-5%" width="110%" height="110%" colorInterpolationFilters="sRGB">
        <feTurbulence
          type="fractalNoise"
          baseFrequency="0.008 0.008"
          numOctaves="2"
          seed="11"
          result="noise"
        />
        <feGaussianBlur in="noise" stdDeviation="4" result="smoothNoise" />
        <feDisplacementMap
          in="SourceGraphic"
          in2="smoothNoise"
          scale="10"
          xChannelSelector="R"
          yChannelSelector="G"
        />
      </filter>
    </defs>
  </svg>
);
