// C# 타입에서 만든 파일 — 손으로 고치지 않는다 (tests/HB.Chat.Tests/ReactTypesTests.cs).

export interface AnswerJson {
  question: string;
  answer?: string | null;
}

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

export interface AttachmentJson {
  name: string;
  bytes: number;
  at: string;
  image: boolean;
}

export interface AttachmentsJson {
  files: AttachmentJson[];
  more: boolean;
  max: number;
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

export interface ChatJson {
  title: string;
  session: string;
  level: string;
  levelName: string;
  levelText: string;
  codex: boolean;
  model: string;
  effort?: string | null;
  contextTokens?: number | null;
  contextWindow?: number | null;
  costUsd?: number | null;
  dashboard?: string | null;
  trashDays?: number | null;
  forkOf?: string | null;
  forkSourceGrew: boolean;
  lastError?: string | null;
  inheritedRules: RuleJson[];
  faces: Record<string, FaceJson>;
  faceLeftMs: number;
  endFaceMs: number;
  user: PersonJson;
  conductor: PersonJson;
  subagents: Record<string, PersonJson>;
  canModeRequest: boolean;
  planNext?: SwitchJson | null;
  askRunMode?: SwitchJson | null;
  chrome?: SwitchJson | null;
  peers?: SwitchJson | null;
  readUpTo: number;
  maxPromptChars: number;
  maxAttachments: number;
  maxAttachmentBytes: number;
}

export interface ChipJson {
  label: string;
  count: number;
}

export interface ConnectionJson {
  name: string;
  kind: string;
  transport: string;
  command?: string | null;
  on: boolean;
  applies: boolean;
  note?: string | null;
  init?: string | null;
  probe?: ProbeJson | null;
  probing: boolean;
  shadowed: boolean;
  alwaysOn: boolean;
  needsLogin: boolean;
  toolCount: number;
  tools: ToolJson[];
}

export interface ConnectionsJson {
  connections: ConnectionJson[];
  statusAt?: string | null;
  codex: boolean;
  runsCommands: boolean;
  unity: string;
  unityProjects: OptionJson[];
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

export interface DocGroupJson {
  name: string;
  folder: string;
  index?: DocLinkJson | null;
  indexAt?: string | null;
  rows: DocRowJson[];
  looseLogs: DocRowJson[];
}

export interface DocLinkJson {
  path: string;
  title: string;
}

export interface DocRowJson {
  doc: DocLinkJson;
  isLog: boolean;
  log?: DocLinkJson | null;
  note: string;
  status?: string | null;
}

export interface DocsJson {
  hasWorkspace: boolean;
  roomFailed: boolean;
  room?: DocGroupJson[] | null;
  recent: DocGroupJson[];
}

export interface FaceJson {
  url?: string | null;
  label: string;
}

export interface LevelJson {
  value: string;
  label: string;
  description: string;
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

export interface MessageJson {
  key: string;
  kind: string;
  line?: number | null;
  at?: string | null;
  who?: PersonJson | null;
  html?: string | null;
  detail?: string | null;
  text?: string | null;
  class?: string | null;
  chips?: ChipJson[] | null;
  narration: boolean;
  interim: boolean;
  fold: boolean;
  failed: boolean;
  chars: number;
  head?: string | null;
  link?: string | null;
  sticker?: string | null;
  answers?: AnswerJson[] | null;
  shot?: string | null;
  room?: string | null;
}

export interface MessagesJson {
  items: MessageJson[];
  trailing: MessageJson[];
  lastLine: number;
  hasMore: boolean;
  reset: boolean;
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

export interface OptionJson {
  value: string;
  label: string;
  disabled: boolean;
}

export interface PersonJson {
  name: string;
  letter: string;
  color?: string | null;
  image?: string | null;
  source?: string | null;
}

export interface ProbeJson {
  ok: boolean;
  needsLogin: boolean;
  error?: string | null;
  tools: number;
  millis: number;
  at: string;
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

export interface RoomInfoJson {
  title?: string | null;
  firstWords: string;
  codex: boolean;
  runsCommands: boolean;
  model: string;
  models: OptionJson[];
  effort: string;
  efforts: OptionJson[];
  level: string;
  levels: LevelJson[];
  workspace: string;
  folder?: string | null;
  branch?: string | null;
  branchFrom?: string | null;
  session?: string | null;
  contextTokens?: number | null;
  contextWindow?: number | null;
  costUsd?: number | null;
  inputTokens: number;
  outputTokens: number;
  createdAt: string;
  lastRunAt?: string | null;
  pack: string;
  packs: OptionJson[];
  allowsAgents: boolean;
  agents?: string[] | null;
  dashboard?: string | null;
  memo?: string | null;
  memoAt?: string | null;
  shells: OptionJson[];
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

export interface RuleJson {
  rule: string;
  source: string;
}

export interface RunsJson {
  items: MessageJson[];
}

export interface SearchHitJson {
  roomId: string;
  title: string;
  line?: number | null;
  who?: string | null;
  at?: string | null;
  snippet: string;
}

export interface SearchJson {
  hits: SearchHitJson[];
  max: number;
  maxQuery: number;
}

export interface ShellView {
  command: string;
  startedAt: string;
  output: string;
}

export interface SideRun {
  runId: string;
  mode: string;
  at: string;
  replies: number;
  errors: number;
  link?: string | null;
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

export interface SwitchJson {
  on: boolean;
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

export interface ToolJson {
  name: string;
  description?: string | null;
}

export interface VisitView {
  call: string;
  agents: string[];
}
