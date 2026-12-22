const R = () => Promise.resolve().then(() => k), { Fragment: j, jsx: e, jsxs: l } = globalThis.__GLOBALS__.ReactJSXRuntime;
"use" in globalThis.__GLOBALS__.React || (globalThis.__GLOBALS__.React.use = () => {
  throw new Error("`use` is not available in this version of React. Make currently only supports React 18, but `use` is only available in React 19+.");
});
globalThis.__GLOBALS__.React;
const { Children: P, cloneElement: O, Component: B, createContext: E, createElement: i, createFactory: I, createRef: $, forwardRef: m, Fragment: F, isValidElement: G, lazy: M, memo: V, Profiler: H, PureComponent: U, startTransition: z, StrictMode: D, Suspense: W, use: Y, useCallback: Z, useContext: J, useDebugValue: K, useDeferredValue: X, useEffect: x, useId: q, useImperativeHandle: Q, useInsertionEffect: ee, useLayoutEffect: te, useMemo: ae, useReducer: re, useRef: se, useState: p, useSyncExternalStore: le, useTransition: oe, version: ne } = globalThis.__GLOBALS__.React;
/**
 * @license lucide-react v0.487.0 - ISC
 *
 * This source code is licensed under the ISC license.
 * See the LICENSE file in the root directory of this source tree.
 */
const v = (a) => a.replace(/([a-z0-9])([A-Z])/g, "$1-$2").toLowerCase(), w = (a) => a.replace(
  /^([A-Z])|[\s-_]+(\w)/g,
  (r, t, s) => s ? s.toUpperCase() : t.toLowerCase()
), c = (a) => {
  const r = w(a);
  return r.charAt(0).toUpperCase() + r.slice(1);
}, d = (...a) => a.filter((r, t, s) => !!r && r.trim() !== "" && s.indexOf(r) === t).join(" ").trim();
/**
 * @license lucide-react v0.487.0 - ISC
 *
 * This source code is licensed under the ISC license.
 * See the LICENSE file in the root directory of this source tree.
 */
var C = {
  xmlns: "http://www.w3.org/2000/svg",
  width: 24,
  height: 24,
  viewBox: "0 0 24 24",
  fill: "none",
  stroke: "currentColor",
  strokeWidth: 2,
  strokeLinecap: "round",
  strokeLinejoin: "round"
};
/**
 * @license lucide-react v0.487.0 - ISC
 *
 * This source code is licensed under the ISC license.
 * See the LICENSE file in the root directory of this source tree.
 */
const y = m(
  ({
    color: a = "currentColor",
    size: r = 24,
    strokeWidth: t = 2,
    absoluteStrokeWidth: s,
    className: n = "",
    children: o,
    iconNode: u,
    ...b
  }, g) => i(
    "svg",
    {
      ref: g,
      ...C,
      width: r,
      height: r,
      stroke: a,
      strokeWidth: s ? Number(t) * 24 / Number(r) : t,
      className: d("lucide", n),
      ...b
    },
    [
      ...u.map(([h, f]) => i(h, f)),
      ...Array.isArray(o) ? o : [o]
    ]
  )
);
/**
 * @license lucide-react v0.487.0 - ISC
 *
 * This source code is licensed under the ISC license.
 * See the LICENSE file in the root directory of this source tree.
 */
const _ = (a, r) => {
  const t = m(
    ({ className: s, ...n }, o) => i(y, {
      ref: o,
      iconNode: r,
      className: d(
        `lucide-${v(c(a))}`,
        `lucide-${a}`,
        s
      ),
      ...n
    })
  );
  return t.displayName = c(a), t;
};
/**
 * @license lucide-react v0.487.0 - ISC
 *
 * This source code is licensed under the ISC license.
 * See the LICENSE file in the root directory of this source tree.
 */
const N = [
  ["path", { d: "M15 21v-8a1 1 0 0 0-1-1h-4a1 1 0 0 0-1 1v8", key: "5wwlr5" }],
  [
    "path",
    {
      d: "M3 10a2 2 0 0 1 .709-1.528l7-5.999a2 2 0 0 1 2.582 0l7 5.999A2 2 0 0 1 21 10v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z",
      key: "1d0kgt"
    }
  ]
], L = _("house", N), S = globalThis.__GLOBALS__.getAssetURL("1b6e82a94b3663abf83b16a25bf1948a0f5bc285.png"), A = [
  { name: "Netflix", bgColor: "bg-red-600", textColor: "text-white" },
  { name: "Prime Video", bgColor: "bg-blue-600", textColor: "text-white" },
  { name: "YouTube", bgColor: "bg-red-500", textColor: "text-white" },
  { name: "YouTube Music", bgColor: "bg-red-700", textColor: "text-white" },
  { name: "Freeplay", bgColor: "bg-gray-200", textColor: "text-gray-900" },
  { name: "Google Play Store", bgColor: "bg-green-600", textColor: "text-white" },
  { name: "Spotify", bgColor: "bg-green-500", textColor: "text-white" },
  { name: "Settings", bgColor: "bg-gray-700", textColor: "text-white" }
];
function T() {
  const [a, r] = p("");
  return x(() => {
    const t = () => {
      r(
        (/* @__PURE__ */ new Date()).toLocaleTimeString("en-US", {
          hour: "2-digit",
          minute: "2-digit",
          hour12: !1
        })
      );
    };
    t();
    const s = setInterval(t, 1e3);
    return () => clearInterval(s);

}, []), /* @__PURE__ */ l("div", { className: "min-h-screen bg-[#0f0f0f] text-white", children: [
    /* @__PURE__ */ l("nav", { className: "flex items-center justify-between px-12 py-4 bg-[#0f0f0f]/95 backdrop-blur-sm sticky top-0 z-50 border-b border-gray-800", children: [
      /* @__PURE__ */ l("div", { className: "flex items-center gap-8", children: [
        /* @__PURE__ */ l("div", { className: "flex items-center gap-2", children: [
          /* @__PURE__ */ e("div", { className: "w-2 h-2 bg-blue-500 rounded-full" }),
          /* @__PURE__ */ e("div", { className: "w-2 h-2 bg-red-500 rounded-full" }),
          /* @__PURE__ */ e("div", { className: "w-2 h-2 bg-yellow-500 rounded-full" }),
          /* @__PURE__ */ e("div", { className: "w-2 h-2 bg-green-500 rounded-full" }),
          /* @__PURE__ */ e("span", { className: "ml-2 text-sm text-gray-400", children: "Prayas TV" })
        ] }),
        /* @__PURE__ */ e("div", { className: "flex items-center gap-6", children: /* @__PURE__ */ l("button", { className: "flex items-center gap-2 text-white border-b-2 border-white pb-1", children: [
          /* @__PURE__ */ e(L, { className: "w-5 h-5" }),
          /* @__PURE__ */ e("span", { className: "text-sm", children: "Home" })
        ] }) })
      ] }),
      /* @__PURE__ */ e("div", { className: "text-white text-lg", children: a })
    ] }),
    /* @__PURE__ */ l("div", { className: "relative h-[500px] mb-8", children: [
      /* @__PURE__ */ l("div", { className: "absolute inset-0", children: [
        /* @__PURE__ */ e(
          "img",
          {
            src: S,
            alt: "Featured content",
            className: "w-full h-full object-cover"
          }
        ),
        /* @__PURE__ */ e("div", { className: "absolute inset-0 bg-gradient-to-r from-black via-black/70 to-transparent" })
      ] }),
      /* @__PURE__ */ l("div", { className: "relative h-full flex flex-col justify-end px-12 pb-12", children: [
        /* @__PURE__ */ e("p", { className: "text-gray-400 text-sm mb-2", children: "Prayas TV" }),
        /* @__PURE__ */ e("h1", { className: "text-6xl mb-2", children: "Welcome Prayas" })
      ] })
    ] }),
    /* @__PURE__ */ l("div", { className: "mb-12 px-12", children: [
      /* @__PURE__ */ e("h2", { className: "text-xl mb-4", children: "Favorite Apps" }),
      /* @__PURE__ */ e("div", { className: "flex gap-4 overflow-x-auto scrollbar-hide", children: A.map((t, s) => /* @__PURE__ */ e(
        "div",
        {
          className: "flex-shrink-0 w-32 cursor-pointer transition-transform hover:scale-105",
          children: /* @__PURE__ */ e("div", { className: `${t.bgColor} ${t.textColor} rounded-lg h-20 flex items-center justify-center mb-2`, children: /* @__PURE__ */ e("span", { className: "text-sm text-center px-2", children: t.name }) })
        },
        s
      )) })
    ] }),
    /* @__PURE__ */ e("div", { className: "h-12" })
  ] });
}
const k = /* @__PURE__ */ Object.freeze(/* @__PURE__ */ Object.defineProperty({
  __proto__: null,
  default: T
}, Symbol.toStringTag, { value: "Module" }));
export {
  R as Code0_8
};

