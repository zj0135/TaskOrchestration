import type {
  BoardColumn,
  InputDeliveryStatus,
  RunStatus,
  TaskInputKind,
  TaskStatus,
} from '../api/contracts.generated'

export type BadgeTone = 'success' | 'warning' | 'danger' | 'neutral' | 'info'

export const boardColumnMeta: Record<
  BoardColumn,
  { label: string; tone: BadgeTone }
> = {
  Unassigned: { label: '待分配', tone: 'neutral' },
  Queued: { label: '排队中', tone: 'neutral' },
  Running: { label: '执行中', tone: 'info' },
  WaitingInput: { label: '等待输入', tone: 'warning' },
  Ready: { label: '待交付', tone: 'success' },
  Completed: { label: '已完成', tone: 'success' },
}

export const taskStatusMeta: Record<
  TaskStatus,
  { label: string; tone: BadgeTone }
> = {
  Submitted: { label: '待分配', tone: 'neutral' },
  Dispatching: { label: '分配中', tone: 'info' },
  Queued: { label: '排队中', tone: 'neutral' },
  Running: { label: '执行中', tone: 'info' },
  WaitingInput: { label: '等待输入', tone: 'warning' },
  Verifying: { label: '验证中', tone: 'info' },
  Ready: { label: '待交付', tone: 'success' },
  Delivering: { label: '交付中', tone: 'info' },
  Completed: { label: '已完成', tone: 'success' },
  Failed: { label: '失败', tone: 'danger' },
  Cancelled: { label: '已取消', tone: 'neutral' },
}

export const runStatusMeta: Record<
  RunStatus,
  { label: string; tone: BadgeTone }
> = {
  Preparing: { label: '准备中', tone: 'info' },
  Running: { label: '运行中', tone: 'info' },
  Waiting: { label: '等待输入', tone: 'warning' },
  Finished: { label: '已结束', tone: 'success' },
  Failed: { label: '失败', tone: 'danger' },
  Interrupted: { label: '已中断', tone: 'warning' },
  Cancelling: { label: '取消中', tone: 'warning' },
  Cancelled: { label: '已取消', tone: 'neutral' },
}

export const inputDeliveryLabels: Record<InputDeliveryStatus, string> = {
  Pending: '等待投递',
  Sent: '已投递给会话',
  Acknowledged: '已确认处理',
  Uncertain: '投递状态待核实',
}

export const inputKindLabels: Record<TaskInputKind, string> = {
  Supplement: '补充要求',
  Answer: '澄清回答',
  Rework: '返工说明',
  Continue: '继续修改',
}

export function formatDuration(ms: number): string {
  if (!Number.isFinite(ms) || ms <= 0) return '0 秒'
  const seconds = Math.round(ms / 1000)
  if (seconds < 60) return `${seconds} 秒`
  const minutes = Math.floor(seconds / 60)
  const rest = seconds % 60
  return rest ? `${minutes} 分 ${rest} 秒` : `${minutes} 分钟`
}

export function formatBytes(value?: string | null): string {
  if (value == null) return '未知'
  const number = Number(value)
  if (!Number.isFinite(number)) return '未知'
  return number < 1024
    ? `${number} B`
    : number < 1024 ** 2
      ? `${(number / 1024).toFixed(1)} KB`
      : number < 1024 ** 3
        ? `${(number / 1024 ** 2).toFixed(1)} MB`
        : `${(number / 1024 ** 3).toFixed(2)} GB`
}
