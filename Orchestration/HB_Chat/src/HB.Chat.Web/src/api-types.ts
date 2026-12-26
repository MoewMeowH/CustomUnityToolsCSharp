// C# 타입에서 만든 파일 — 손으로 고치지 않는다 (tests/HB.Chat.Tests/ReactTypesTests.cs).

export interface AgyJson {
  enabled: boolean;
  telemetryOff: boolean;
  loadError?: string | null;
  exe?: string | null;
  version?: string | null;
  verified: boolean;
  verifiedVersion?: string | null;
  verifiedAt?: string | null;
  currentFolder: string;
  relayProblem?: string | null;
  runModeFolder: string;
  busy: boolean;
  archiveCount: number;
  relaySettings: string;
  problems: string[];
  relayText?: string | null;
  globalSettings: string;
  warnings: string[];
  suggestedText: string;
  openSuggestion: boolean;
  lastCanary?: string | null;
}

export interface AnswerJson {
  question: string;
  answer?: string | null;
}

export interface AppMcpJson {
  name: string;
  transport: string;
  command: string;
  rooms: number;
  secrets: string[];
  alwaysOn: boolean;
}

export interface AppWritesJson {
  ask: boolean;
  loadError?: string | null;
  warnings: string[];
  folders: string[];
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
  until: string;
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
  filterNote?: string | null;
  files: ChangeFileJson[];
  stagedNotMine: ChangeFileJson[];
  stagedNotMineCount: number;
  orphans: DiffComment[];
  addCommand?: string | null;
  addPrompt?: string | null;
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

export interface CliJson {
  seen?: string | null;
  checked?: string | null;
  checkedAt?: string | null;
  needsCheck: boolean;
  running: boolean;
  lastTest?: CliTestJson | null;
}

export interface CliStepJson {
  name: string;
  state: string;
  detail?: string | null;
}

export interface CliTestJson {
  at: string;
  version?: string | null;
  passed: boolean;
  error?: string | null;
  steps: CliStepJson[];
}

export interface CliToolJson {
  name: string;
  label: string;
  exe?: string | null;
  installed?: string | null;
  latest?: string | null;
  canaryAgain: boolean;
  install: boolean;
  installText?: string | null;
  whyNot?: string | null;
}

export interface CliUpdateJson {
  label: string;
  at: string;
  install: boolean;
  before?: string | null;
  after?: string | null;
  ok: boolean;
  output: string;
}

export interface CodexFolderJson {
  name: string;
  on: boolean;
}

export interface ConnectJson {
  tools: CliToolJson[];
  toolsBusy: boolean;
  toolsCheckedAt?: string | null;
  lastUpdate?: CliUpdateJson | null;
  paths: PathJson[];
  pathsError?: string | null;
  cli: CliJson;
  agy: AgyJson;
  codexError?: string | null;
  codexExe?: string | null;
  codexModels: string[];
  codexFolders: CodexFolderJson[];
  mcpError?: string | null;
  mcpWarnings: string[];
  mcp: AppMcpJson[];
  imports: McpImportJson[];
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

export interface DataJson {
  files: number;
  sessions: number;
  bytes: number;
  runningRooms: number;
}

export interface DecorJson {
  pack: string;
  packs: OptionJson[];
  faces: FaceRowJson[];
  tags: string[];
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

export interface FaceRowJson {
  name: string;
  label: string;
  tag?: string | null;
  defaultTag: string;
  url?: string | null;
}

export interface FileJson {
  path: string;
  text?: string | null;
  html?: string | null;
  why?: string | null;
}

export interface FileRefJson {
  ref: string;
  path: string;
  line?: number | null;
}

export interface FileRefsJson {
  files: FileRefJson[];
}

export interface FindHitJson {
  line?: number | null;
  key?: string | null;
  who: string;
  at?: string | null;
  snippet: string;
}

export interface FindJson {
  hits: FindHitJson[];
  total: number;
  max: number;
}

export interface FoldersJson {
  path: string;
  parent?: string | null;
  name: string;
  folders: string[];
  more: boolean;
  why?: string | null;
  files: string[];
}

export interface FoundRepoJson {
  path: string;
  name: string;
  why?: string | null;
  workspace?: string | null;
  target: boolean;
}

export interface GeneralJson {
  theme: string;
  themes: OptionJson[];
  notifyBody: boolean;
  profilesError?: string | null;
  profiles: ProfileRowJson[];
  maxProfileName: number;
  maxImageKb: number;
  snippets: SnippetJson[];
  maxSnippetName: number;
  maxSnippetText: number;
  maxSnippets: number;
}

export interface HomeJson {
  loadError?: string | null;
  listLost: boolean;
  brokenRooms?: string | null;
  notices: WorktreeNoticeJson[];
  workspaces: HomeWorkspaceJson[];
  levels: LevelJson[];
  models: OptionJson[];
  defaultModel: string;
  efforts: OptionJson[];
  codexModels: OptionJson[];
  codexEfforts: OptionJson[];
  worktreeFolder: string;
}

export interface HomeWorkspaceJson {
  name: string;
  path: string;
  codex: boolean;
}

export interface LevelJson {
  value: string;
  label: string;
  description: string;
}

export interface LimitAlertJson {
  id: string;
  title: string;
  text: string;
  level?: string | null;
}

export interface LimitSourceJson {
  name: string;
  plan?: string | null;
  usingOverage: boolean;
  stale: boolean;
  missing?: string | null;
  summary: LimitWindowJson[];
  windows: LimitWindowJson[];
  resetCredits?: number | null;
  at?: string | null;
  from?: string | null;
}

export interface LimitWindowJson {
  label: string;
  text: string;
  level?: string | null;
  percent: number;
  reset: string;
}

export interface LimitsJson {
  sources: LimitSourceJson[];
  alerts: LimitAlertJson[];
}

export interface LiveEvent {
  kind: string;
  text?: string | null;
  prompt?: string | null;
  startedAt?: string | null;
  ok?: boolean | null;
  busy?: boolean | null;
  queued?: number | null;
  costUsd?: number | null;
  pending?: string[] | null;
  pendingItems?: QueuedMessage[] | null;
  unsent?: QueuedMessage[] | null;
  approval?: ApprovalView | null;
  question?: QuestionView | null;
  answers?: Record<string, string> | null;
  files?: ShownView | null;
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

export interface LiveHtmlJson {
  cut: number;
  done: string;
  tail: string;
}

export interface McpImportJson {
  scope: string;
  name: string;
  command: string;
  added: boolean;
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
  raw?: string | null;
  link?: string | null;
  run?: string | null;
  sticker?: string | null;
  answers?: AnswerJson[] | null;
  shot?: string | null;
  files?: ShownFileView[] | null;
  room?: string | null;
}

export interface MessagesJson {
  items: MessageJson[];
  trailing: MessageJson[];
  lastLine: number;
  hasMore: boolean;
  reset: boolean;
  session: string;
  undoLine?: number | null;
  undone?: UndoneJson | null;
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

export interface OpinionFindingJson {
  id: string;
  severity: string;
  location?: string | null;
  problem: string;
  html: string;
}

export interface OpinionJson {
  step: number;
  who: PersonJson;
  class: string;
  detail?: string | null;
  link?: string | null;
  failed: boolean;
  findings?: OpinionFindingJson[] | null;
  html: string;
  chars: number;
  fold: boolean;
}

export interface OpinionVerdictJson {
  key: string;
  verdict: string;
  label: string;
  steps: number[];
  findingIds: string[];
  summary: string;
  reason?: string | null;
  severity?: string | null;
  file?: string | null;
  request: boolean;
}

export interface OpinionsJson {
  runId: string;
  mode: string;
  reason?: string | null;
  at: string;
  link?: string | null;
  line?: number | null;
  key: string;
  answers: OpinionJson[];
  verdicts: OpinionVerdictJson[];
}

export interface OptionJson {
  value: string;
  label: string;
  disabled: boolean;
}

export interface PathJson {
  key: string;
  path?: string | null;
  from: string;
  setting?: string | null;
  why?: string | null;
}

export interface PersonJson {
  name: string;
  letter: string;
  color?: string | null;
  image?: string | null;
  source?: string | null;
}

export interface PostedJson {
  id?: string | null;
  text?: string | null;
  failed: boolean;
}

export interface ProbeJson {
  ok: boolean;
  needsLogin: boolean;
  error?: string | null;
  tools: number;
  millis: number;
  at: string;
}

export interface ProfileRowJson {
  key: string;
  label: string;
  defaultName: string;
  name?: string | null;
  color?: string | null;
  imageUrl?: string | null;
  letter: string;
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
  unsure?: boolean | null;
}

export interface RepoAddedJson {
  ok: boolean;
  steps: RepoStepJson[];
  changed?: RepoPreviewJson | null;
}

export interface RepoPreviewJson {
  stop?: string | null;
  new: string[];
  old: string[];
  removed: string[];
  differ: string[];
  settings: string;
  gaps: string[];
  mcp: string;
  mcpDll?: string | null;
  needPublish: boolean;
  mcpCommand?: string | null;
  hasHooks: boolean;
  target: boolean;
  workspace?: string | null;
  git: string;
  ignore: string[];
  noPushGuard: boolean;
  seen: string;
}

export interface RepoStepJson {
  step: string;
  state: string;
  note?: string | null;
}

export interface ReposJson {
  repos: FoundRepoJson[];
  more: boolean;
  noRules?: string | null;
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
  canLead: boolean;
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
  sub: boolean;
  worktree: boolean;
  effort: string;
  efforts: string[];
  fromBranch?: string | null;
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
  steps?: string | null;
  workspace: string;
  statusLine?: string | null;
  needsYou: boolean;
  lead?: string | null;
}

export interface RoomStatus {
  category?: string | null;
  detail?: string | null;
  needsAction?: string | null;
}

export interface RoomTitleJson {
  id: string;
  title?: string | null;
  shown: string;
  workspace: string;
  level: string;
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

export interface ShareRowJson {
  room?: string | null;
  title: string;
  percent: number;
  subPercent: number;
}

export interface ShareTableJson {
  source: string;
  hours: number;
  rows: ShareRowJson[];
}

export interface SharesJson {
  tables: ShareTableJson[];
}

export interface ShellView {
  command: string;
  startedAt: string;
  output: string;
}

export interface ShownDocJson {
  html?: string | null;
  text?: string | null;
  why?: string | null;
  cut: boolean;
}

export interface ShownFileView {
  name: string;
  bytes: number;
  image: boolean;
  url?: string | null;
  doc?: string | null;
}

export interface ShownView {
  id: string;
  at: string;
  note?: string | null;
  files: ShownFileView[];
}

export interface SideJson {
  trash: number;
  cliBanner?: string | null;
}

export interface SideRun {
  runId: string;
  mode: string;
  at: string;
  replies: number;
  errors: number;
  link?: string | null;
}

export interface SnippetJson {
  name: string;
  text: string;
}

export interface StepItem {
  id: string;
  subject: string;
  status: string;
}

export interface SubPickJson {
  id: string;
  title: string;
  workspace: string;
  levelName: string;
  why?: string | null;
  willAsk: boolean;
}

export interface SubReportJson {
  kind: string;
  blocked: boolean;
  text: string;
  at: string;
  delivered: boolean;
}

export interface SubRoomJson {
  id: string;
  title: string;
  levelName: string;
  branch?: string | null;
  ahead?: number | null;
  report?: SubReportJson | null;
}

export interface SubRoomsJson {
  wake: boolean;
  rooms: SubRoomJson[];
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

export interface TrashJson {
  rooms: TrashRoomJson[];
}

export interface TrashRoomJson {
  id: string;
  title: string;
  deletedAt: string;
  daysLeft: number;
}

export interface UndoOutcome {
  step: string;
  prompt?: string | null;
  warning?: string | null;
}

export interface UndoPreview {
  ask: string;
  canFiles: boolean;
  whyNoFiles?: string | null;
  files: string[];
  skipped: string[];
  agentFiles: string[];
  commands: number;
}

export interface UndoneJson {
  id: string;
  text: string;
}

export interface UnityRowJson {
  name: string;
  path: string;
  fromConfig: boolean;
  exists: boolean;
  unusable?: string | null;
  rooms: number;
  measure: boolean;
}

export interface VisitView {
  call: string;
  agents: string[];
}

export interface WorkJson {
  mcpServer: string;
  workspacesError?: string | null;
  workspaceWarnings: string[];
  workspaces: WorkspaceRowJson[];
  appWrites?: AppWritesJson | null;
  chromeBrowser: string;
  unityCli?: string | null;
  unityError?: string | null;
  unityWarnings: string[];
  unity: UnityRowJson[];
  rooms: RoomTitleJson[];
}

export interface WorkspaceRowJson {
  name: string;
  path: string;
  fromConfig: boolean;
  exists: boolean;
  unusable?: string | null;
  mcp: string;
  mcpCommand?: string | null;
  hasHooks: boolean;
  rooms: number;
}

export interface WorktreeNoticeJson {
  id: string;
  path: string;
  text: string;
}
