import type { FrameMode } from './frame-document';

/** The bodies the dark-theme mode is chosen for (VIN-253), as data: a new kind of mail is a new row here, not new test code. */
export interface FrameModeCase {
  name: string;
  html: string;
  expected: FrameMode;
  format?: 'html' | 'text';
}

const TEXT =
  'Hello, here is the news of the week, with enough words to be a letter and not a picture. '.repeat(
    3,
  );

export const FRAME_MODE_CASES: FrameModeCase[] = [
  { name: 'plain text', html: TEXT, format: 'text', expected: 'inverted' },
  { name: 'a simple html letter', html: `<p>${TEXT}</p>`, expected: 'inverted' },
  {
    name: 'a light newsletter: grey outside, white inside',
    html: `<table bgcolor="#f4f4f4" width="100%"><tr><td><table bgcolor="#ffffff"><tr><td style="color:#222222">${TEXT}</td></tr></table></td></tr></table>`,
    expected: 'inverted',
  },
  {
    name: 'a dark design: dark body background',
    html: `<body style="background-color:#111111"><p style="color:#eeeeee">${TEXT}</p></body>`,
    expected: 'paper',
  },
  {
    name: 'a dark design: dark wrapper table with bgcolor',
    html: `<table width="100%" bgcolor="#101820"><tr><td style="color:#ffffff">${TEXT}</td></tr></table>`,
    expected: 'paper',
  },
  {
    name: 'a dark design written as a style shorthand',
    html: `<div style="background: #000 none repeat"><p style="color:#fff">${TEXT}</p></div>`,
    expected: 'paper',
  },
  {
    name: 'a dark band inside a light page does not make the page dark',
    html: `<table bgcolor="#ffffff"><tr><td bgcolor="#000000" style="color:#fff">Header</td></tr><tr><td>${TEXT}</td></tr></table>`,
    expected: 'inverted',
  },
  {
    name: 'text over a background picture',
    html: `<table background="data:image/png;base64,AAAA"><tr><td style="color:#ffffff">${TEXT}</td></tr></table>`,
    expected: 'paper',
  },
  {
    name: 'text over a background picture in a style',
    html: `<div style="background-image:url(data:image/png;base64,AAAA)"><p>${TEXT}</p></div>`,
    expected: 'paper',
  },
  {
    name: 'a picture with a few words',
    html: '<p><img src="data:image/png;base64,AAAA" alt="Poster"></p><p>See you!</p>',
    expected: 'paper',
  },
  {
    name: 'a letter with a logo is still a letter',
    html: `<p><img src="data:image/png;base64,AAAA" alt="Logo"></p><p>${TEXT}</p>`,
    expected: 'inverted',
  },
  {
    name: 'light text and no page color: written for a dark page',
    html: `<p style="color:#f0f0f0">${TEXT}</p>`,
    expected: 'paper',
  },
  {
    name: "light text on a light page color is the sender's problem, nothing to do with the filter",
    html: `<body bgcolor="#ffffff"><p style="color:#f0f0f0">${TEXT}</p></body>`,
    expected: 'inverted',
  },
  {
    name: 'a color that is not understood is no page color',
    html: `<div style="background-color:var(--x)"><p>${TEXT}</p></div>`,
    expected: 'inverted',
  },
  {
    name: 'a transparent background is no page color',
    html: `<div style="background-color:rgba(0,0,0,0.1)"><p>${TEXT}</p></div>`,
    expected: 'inverted',
  },
];
