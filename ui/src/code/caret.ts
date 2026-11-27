// Where the caret sits among a textarea's visual lines: hard line breaks and word wrap both count.
// A hidden mirror div with the same font, width and wrapping lays out the text up to the caret,
// followed by a marker span holding the rest; the marker's top is the caret line's top.

const COPIED = [
  'fontFamily',
  'fontSize',
  'fontWeight',
  'fontStyle',
  'fontVariant',
  'fontStretch',
  'fontFeatureSettings',
  'letterSpacing',
  'wordSpacing',
  'lineHeight',
  'textTransform',
  'textIndent',
  'tabSize',
  'wordBreak',
] as const;

function caretTops(el: HTMLTextAreaElement, positions: number[]): number[] {
  const style = getComputedStyle(el);
  const mirror = document.createElement('div');
  const s = mirror.style;
  for (const key of COPIED) s[key] = style[key];
  s.position = 'absolute';
  s.visibility = 'hidden';
  s.top = '0';
  s.left = '-99999px';
  s.boxSizing = 'content-box';
  s.padding = '0';
  s.border = '0';
  // clientWidth leaves out a shown scrollbar, so the mirror wraps exactly where the textarea does.
  s.width = `${el.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight)}px`;
  s.whiteSpace = 'pre-wrap';
  s.overflowWrap = 'break-word';
  document.body.appendChild(mirror);
  try {
    return positions.map(pos => {
      mirror.textContent = el.value.slice(0, pos);
      const marker = document.createElement('span');
      marker.textContent = el.value.slice(pos) || '.';
      mirror.appendChild(marker);
      return marker.offsetTop;
    });
  } finally {
    mirror.remove();
  }
}

/** Whether a collapsed caret is on the textarea's first and/or last visual line. */
export function caretLine(el: HTMLTextAreaElement): { first: boolean; last: boolean } {
  const pos = el.selectionStart;
  const [top, start, end] = caretTops(el, [pos, 0, el.value.length]);
  const half = (parseFloat(getComputedStyle(el).lineHeight) || 20) / 2;
  return { first: Math.abs(top - start) < half, last: Math.abs(top - end) < half };
}
