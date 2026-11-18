import Markdown from "react-markdown";
import remarkGfm from "remark-gfm";

function hideChoiceMarkers() {
  function visit(node, inQuote = false) {
    if (inQuote && node.type === "text") {
      node.value = node.value.replace(/[^\S\n]+□(?=[^\S\n]+(?:hay\b|hoặc\b|\/)|[^\S\n]*$)/gmu, "");
    }
    for (const child of node.children ?? []) {
      visit(child, inQuote || node.type === "blockquote");
    }
  }

  return tree => visit(tree);
}

const plugins = [remarkGfm, hideChoiceMarkers];
const components = {
  table({ node, ...props }) {
    return <div className="markdown-table" role="region" aria-label="Bảng nội dung" tabIndex={0}>
      <table {...props} />
    </div>;
  }
};

export default function ChatMarkdown({ text }) {
  return <div className="chat-markdown">
    <Markdown remarkPlugins={plugins} components={components} disallowedElements={["img"]} skipHtml>{text}</Markdown>
  </div>;
}
