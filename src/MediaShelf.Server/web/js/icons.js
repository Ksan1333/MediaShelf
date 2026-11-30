// アイコン（線 1.8、角は丸く、1 つの系統にそろえる）。絵文字は使わない
const svg = (body, size = 24) => `<svg width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${body}</svg>`;

export const icon = {
  gallery: (s) => svg('<rect x="3.5" y="3.5" width="7" height="7" rx="1.5"/><rect x="13.5" y="3.5" width="7" height="7" rx="1.5"/><rect x="3.5" y="13.5" width="7" height="7" rx="1.5"/><rect x="13.5" y="13.5" width="7" height="7" rx="1.5"/>', s),
  transfer: (s) => svg('<path d="M7 4v13"/><path d="M3.5 13.5 7 17l3.5-3.5"/><path d="M17 20V7"/><path d="M13.5 10.5 17 7l3.5 3.5"/>', s),
  search: (s) => svg('<circle cx="11" cy="11" r="6.5"/><path d="m20 20-4.2-4.2"/>', s),
  settings: (s) => svg('<circle cx="12" cy="12" r="3"/><path d="M12 2.8v2.4M12 18.8v2.4M4.2 7.5l2.1 1.2M17.7 15.3l2.1 1.2M4.2 16.5l2.1-1.2M17.7 8.7l2.1-1.2"/><circle cx="12" cy="12" r="7"/>', s),
  back: (s) => svg('<path d="M15 5l-7 7 7 7"/>', s),
  close: (s) => svg('<path d="M6 6l12 12M18 6 6 18"/>', s),
  bookmark: (s) => svg('<path d="M6.5 3.5h11v17l-5.5-4-5.5 4z"/>', s),
  bookmarkOn: (s) => svg('<path d="M6.5 3.5h11v17l-5.5-4-5.5 4z" fill="currentColor"/>', s),
  pages: (s) => svg('<rect x="4" y="3.5" width="6.5" height="7.5" rx="1"/><rect x="13.5" y="3.5" width="6.5" height="7.5" rx="1"/><rect x="4" y="13" width="6.5" height="7.5" rx="1"/><rect x="13.5" y="13" width="6.5" height="7.5" rx="1"/>', s),
  book: (s) => svg('<path d="M4 5.5c2.5-1.3 5.5-1.3 8 .5v13c-2.5-1.8-5.5-1.8-8-.5z"/><path d="M20 5.5c-2.5-1.3-5.5-1.3-8 .5v13c2.5-1.8 5.5-1.8 8-.5z"/>', s),
  wifi: (s) => svg('<path d="M2.5 9a14 14 0 0 1 19 0"/><path d="M5.5 12.5a9.5 9.5 0 0 1 13 0"/><path d="M8.7 15.8a5 5 0 0 1 6.6 0"/><circle cx="12" cy="19" r="1" fill="currentColor"/>', s),
  cloudOff: (s) => svg('<path d="M3 3l18 18"/><path d="M8.5 6.3A6 6 0 0 1 17.6 10 4 4 0 0 1 20 17.2M16 18H7a4.5 4.5 0 0 1-1.6-8.7"/>', s),
  layout: (s) => svg('<rect x="3.5" y="5" width="17" height="14" rx="1.5"/><path d="M12 5v14"/>', s),
  check: (s) => svg('<path d="M5 12.5l4.5 4.5L19 7.5"/>', s),
  download: (s) => svg('<path d="M12 4v11"/><path d="M7.5 10.5 12 15l4.5-4.5"/><path d="M5 19.5h14"/>', s),
  trash: (s) => svg('<path d="M4.5 7h15"/><path d="M9.5 7V4.5h5V7"/><path d="M6.5 7l1 12.5h9l1-12.5"/>', s),
  chevron: (s) => svg('<path d="M9 5l7 7-7 7"/>', s),
  folder: (s) => svg('<path d="M3.5 7.5a2 2 0 0 1 2-2h4l2 2h7a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2z"/>', s),
  folderPlus: (s) => svg('<path d="M3.5 7.5a2 2 0 0 1 2-2h4l2 2h7a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2z"/><path d="M12 11v5M9.5 13.5h5"/>', s),
  upload: (s) => svg('<path d="M12 15V4"/><path d="M7.5 8.5 12 4l4.5 4.5"/><path d="M5 19.5h14"/>', s),
  play: (s) => svg('<path d="M8 5.5v13l10.5-6.5z"/>', s),
  file: (s) => svg('<path d="M6.5 3.5h7l4 4v13h-11z"/><path d="M13.5 3.5v4h4"/>', s),
  image: (s) => svg('<rect x="3.5" y="4.5" width="17" height="15" rx="2"/><circle cx="9" cy="10" r="1.8"/><path d="m4 17.5 5-5 4 4 2.5-2.5 4.5 4.5"/>', s),
  share: (s) => svg('<path d="M12 3.5v11"/><path d="M8 7.5l4-4 4 4"/><path d="M7 10.5H5.5v10h13v-10H17"/>', s),
};
