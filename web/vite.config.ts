import { cpSync } from "node:fs";
import vue from "@vitejs/plugin-vue";
import { defineConfig } from "vite";

// What the PDF viewer loads when a file needs it: fonts, character tables and decoders.
for (const folder of ["cmaps", "iccs", "standard_fonts", "wasm"])
  cpSync(`node_modules/pdfjs-dist/${folder}`, `public/pdf/${folder}`, { recursive: true });

export default defineConfig({
  plugins: [vue()],
  server: { proxy: { "/api": "http://localhost:8080" } },
});
