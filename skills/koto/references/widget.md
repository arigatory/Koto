# Embedding the koto-agent React widget

`koto-agent` on npm: an AI chat widget for React that works on top of the host app's OpenAPI spec. **HTTP to your API
runs in the browser** (same cookies as the app); the agent-server only talks to the LLM. Full docs: the package README
on npm and https://koto-agent.ru.

A `publicKey` (safe in the browser): register at koto-agent.ru and upload the spec, or self-hosted `POST /api/specs`
with `{content}` and a JWT. Do not send a host URL: the widget uses `baseUrl`, else `window.location.origin`, plus the
path from the spec. History lives on the server: the widget posts only the new `message` and `connectionId`.

```jsx
import KotoAgent from 'koto-agent'          // npm install koto-agent; peers react@^18, react-dom@^18
import 'koto-agent/dist/style.css'

<KotoAgent agentUrl="https://agent.example.com" publicKey="pk_..." mode="floating" theme="auto"
  onMessage={() => refetchData()}
  request={(url, init) => fetch(url, { ...init, headers: { ...init.headers, Authorization: `Bearer ${token}` } })} />
```

`request` (only when the app needs its own client) gets the resolved URL and fetch-style `init` and returns a
`Response`, `{ status, data }` or a string; with axios pass `baseUrl={api.defaults.baseURL}`. Other props: `baseUrl`,
`position`, `title`, `placeholder`, `initialOpen`, `width`/`height`, `userId`, `model`, `className`, `authHeader`, `skin`
(`default` | `minimal` | `contrast`), `tokens` (`--koto-*` values: `{ accent: '#2563eb' }`); styles are under
`.koto-root`. Widget strings are Russian. SignalR at `${agentUrl}/chatHub`: the proxy passes WebSockets (in Vite proxy
`/chatHub` with `ws: true` and `/api/agent`, `agentUrl=''`).
