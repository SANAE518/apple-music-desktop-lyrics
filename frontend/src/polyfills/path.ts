// Minimal browser path polyfill for kuromoji dictionary URL joining
export function join(...parts: string[]): string {
  return parts
    .filter(Boolean)
    .join('/')
    .replace(/\/+/g, '/');
}

export default { join };
