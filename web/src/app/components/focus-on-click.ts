/**
 * Safari doesn't focus a button on click. The chat page returns focus to whatever opened the citation panel, so the
 * opener must really be the focused element; call this from the click handler before emitting.
 */
export function focusOnClick(event: Event): void {
  (event.currentTarget as HTMLElement).focus();
}
