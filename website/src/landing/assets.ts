// Screenshots come straight from the repository, so they never drift. The web UI is German only,
// so there is one picture per name and colour mode. '@screenshots' is docs/screenshots (or
// DOCS_DIR/screenshots), see astro.config.mjs.
const files = import.meta.glob<ImageMetadata>('@screenshots/*.webp', { eager: true, import: 'default' })
const byName = new Map(Object.entries(files).map(([path, img]) => [path.slice(path.lastIndexOf('/') + 1), img]))

/** docs/screenshots/<name>-<mode>.webp. A missing file fails the build. */
export function shot(name: string, mode: 'light' | 'dark'): ImageMetadata {
  const file = `${name}-${mode}.webp`
  const img = byName.get(file)
  if (!img) throw new Error(`missing screenshot docs/screenshots/${file}`)
  return img
}
