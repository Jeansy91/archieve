import MarkdownIt from "markdown-it";

// HTML stays off, so a description cannot bring scripts along.
const markdown = new MarkdownIt({ html: false, linkify: true, breaks: true });
// Only whole addresses: "name.com" in a text is not meant as a link.
markdown.linkify.set({ fuzzyLink: false, fuzzyEmail: false });
// The page may only load pictures from this server. Without the rule, they become links.
markdown.disable("image");

// The title of the page is the only h1.
markdown.core.ruler.push("lower_headings", (state) => {
  for (const token of state.tokens)
    if (token.type.startsWith("heading_")) token.tag = `h${Math.min(6, Number(token.tag.slice(1)) + 1)}`;
});

markdown.renderer.rules["link_open"] = (tokens, i, options, _env, self) => {
  tokens[i]!.attrSet("target", "_blank");
  tokens[i]!.attrSet("rel", "noopener noreferrer");
  return self.renderToken(tokens, i, options);
};

export const toHtml = (text: string) => markdown.render(text);
