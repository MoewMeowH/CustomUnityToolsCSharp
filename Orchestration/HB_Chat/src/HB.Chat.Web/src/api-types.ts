// C# 타입에서 만든 파일 — 손으로 고치지 않는다 (tests/HB.Chat.Tests/ReactTypesTests.cs).

export interface ApprovalView {
  id: string;
  tool: string;
  summary: string;
  description?: string | null;
  expiresAt: string;
  truncated: boolean;
  extra?: string | null;
  risky: boolean;
  plan: boolean;
  fromAgent: boolean;
  backgroundMinutes?: number | null;
  mode?: ModeCard | null;
  roomOpen?: RoomOpenCard | null;
  outsideWrite: boolean;
  turnAllow: boolean;
  alwaysFolder?: string | null;
}

export interface BgTaskView {
  id: string;
  kind: string;
  description?: string | null;
  agent?: string | null;
  fromAgent: boolean;
  since: string;
}

export interface BrowserView {
  open: boolean;
  url?: string | null;
  title?: string | null;
  blocked?: string | null;
}

export interface ChangeDiffJson {
  path: string;
  note?: string | null;
  token?: string | null;
  lines: DiffLine[];
  comments: DiffComment[];
}

export interface ChangeFileJson {
  path: string;
  oldPath?: string | null;
  status: string;
  staged: boolean;
  origin: "Mine" | "Other" | "Unknown";
  otherName?: string | null;
  otherCount: number;
}

export interface ChangesJson {
  root?: string | null;
  error?: string | null;
  working: string[];
  myEdits: RoomEdit[];
  mine: number;
  other: number;
  unknown: number;
  truncated: boolean;
  hidden: number;
  files: ChangeFileJson[];
  stagedNotMine: ChangeFileJson[];
  stagedNotMineCount: number;
  orphans: DiffComment[];
  addCommand?: string | null;
}

export interface DiffComment {
  id: string;
  path: string;
  token: string;
  row: number;
  oldLine?: number | null;
  newLine?: number | null;
  kind: "Meta" | "Hunk" | "Add" | "Del" | "Ctx" | "Note" | "None";
  line: string;
  text: string;
  at: string;
}

export interface DiffLine {
  row: number;
  text: string;
  kind: "Meta" | "Hunk" | "Add" | "Del" | "Ctx" | "Note" | "None";
  old?: number | null;
  new?: number | null;
  anchored: boolean;
}

export interface LiveEvent {
  kind: string;
  text?: string | null;
  prompt?: string | null;
  ok?: boolean | null;
  busy?: boolean | null;
  queued?: number | null;
  costUsd?: number | null;
  pending?: string[] | null;
  pendingItems?: QueuedMessage[] | null;
  approval?: ApprovalView | null;
  question?: QuestionView | null;
  answers?: Record<string, string> | null;
  face?: string | null;
  contextTokens?: number | null;
  contextWindow?: number | null;
  detail?: string | null;
  taskId?: string | null;
  narration?: boolean | null;
  subagents?: SubagentBubble[] | null;
  steps?: StepItem[] | null;
  status?: RoomStatus | null;
  task?: TaskEvent | null;
  backgroundCount?: number | null;
  backgroundUntil?: string | null;
  tasks?: BgTaskView[] | null;
  logged?: boolean | null;
  terminals?: TerminalView[] | null;
  termId?: string | null;
  data?: string | null;
  offset?: number | null;
  browser?: BrowserView | null;
  trust?: boolean | null;
  shell?: ShellView | null;
  call?: string | null;
  phase?: string | null;
  agents?: string[] | null;
  visits?: VisitView[] | null;
}

export interface ModeAgent {
  name: string;
  provider: string;
  model: string;
  reasoning?: string | null;
}

export interface ModeCall {
  kind?: string | null;
  second: boolean;
}

export interface ModeCard {
  mode: string;
  description?: string | null;
  reason?: string | null;
  inputHead: string;
  inputChars: number;
  files: string[];
  images: number;
  rows: ModeCardRow[];
  agents: ModeAgent[];
  error?: string | null;
  followUp: boolean;
  prefilled: boolean;
  kinds: ModeKind[];
  hasSecond: boolean;
  call: ModeCall;
  efforts: string[];
  inputCut: boolean;
  inputHeadLimit: number;
}

export interface ModeCardRow {
  agent: string;
  roles: string[];
  pick: string;
  effort?: string | null;
  second: boolean;
}

export interface ModeKind {
  name: string;
  role: string;
}

export interface ModePick {
  mode: string;
  rows: Record<string, ModeRowPick>;
  call: ModeCall;
}

export interface ModeRowPick {
  agent: string;
  effort?: string | null;
}

export interface QuestionItem {
  question: string;
  header?: string | null;
  multiSelect: boolean;
  options: QuestionOption[];
}

export interface QuestionOption {
  label: string;
  description?: string | null;
}

export interface QuestionView {
  id: string;
  questions: QuestionItem[];
  expiresAt: string;
}

export interface QueuedMessage {
  id: string;
  text: string;
  pick?: ModePick | null;
}

export interface RoomEdit {
  path: string;
  at: string;
  tool: string;
}

export interface RoomOpenCard {
  workspace: string;
  level: string;
  model: string;
  title?: string | null;
  prompt: string;
  workspaces: string[];
  models: string[];
  levels: string[];
  fromLevel: string;
  note?: string | null;
  fromWorkspace?: string | null;
}

export interface RoomRow {
  id: string;
  title: string;
  activity: string;
  failed: boolean;
  unread: number;
  face: string;
  lastAt: string;
  preview?: string | null;
  faceUrl?: string | null;
  background: number;
}

export interface RoomStatus {
  category?: string | null;
  detail?: string | null;
  needsAction?: string | null;
}

export interface ShellView {
  command: string;
  startedAt: string;
  output: string;
}

export interface StepItem {
  id: string;
  subject: string;
  status: string;
}

export interface SubagentBubble {
  taskId: string;
  toolUseId?: string | null;
  agent?: string | null;
  title?: string | null;
  said: SubagentSaid[];
  toolUses?: number | null;
  done: boolean;
  status?: string | null;
  summary?: string | null;
}

export interface SubagentSaid {
  text: string;
  narration: boolean;
}

export interface TaskEvent {
  phase: string;
  taskId: string;
  agent?: string | null;
  description?: string | null;
  status?: string | null;
  toolUses?: number | null;
  kind?: string | null;
  outputFile?: string | null;
  toolUseId?: string | null;
  summary?: string | null;
}

export interface TerminalView {
  id: string;
  kind: "Agent" | "Shell";
  name: string;
  command: string;
  running: boolean;
  exitCode?: number | null;
  startedAt: string;
  endedAt?: string | null;
  stoppedBy?: string | null;
}

export interface VisitView {
  call: string;
  agents: string[];
}
