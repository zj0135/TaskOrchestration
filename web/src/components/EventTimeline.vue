<script setup lang="ts">
import { ref } from 'vue'
import type { TaskEventDto } from '../api/contracts.generated'
import { date } from '../composables/forms'
import StatusBadge from './StatusBadge.vue'
import ToolCallPanel from './ToolCallPanel.vue'

defineProps<{
  events: TaskEventDto[]
  emptyText?: string
}>()

const expandedLogs = ref<Record<string, boolean>>({})

function asObject(payload: unknown): Record<string, unknown> {
  return payload && typeof payload === 'object' && !Array.isArray(payload)
    ? (payload as Record<string, unknown>)
    : {}
}

function asString(obj: Record<string, unknown>, key: string): string {
  const val = obj[key]
  return typeof val === 'string' ? val : ''
}

function heading(event: TaskEventDto): string {
  const p = asObject(event.payload)
  switch (event.type) {
    case 'task.submitted':
      return `任务已发布 · ${asString(p, 'displayNumber') || ''}`
    case 'task.dispatch_blocked':
      return `等待分配配置：${asString(p, 'reason')}`
    case 'task.assigned':
      return `已分配给 ${asString(p, 'agentName') || '实施 Agent'}，理由：${asString(p, 'reason')}`
    case 'task.waiting_input':
      return `等待补充输入：${asString(p, 'question')}`
    case 'task.input_added':
      return `已提交${asString(p, 'kind') === 'Answer' ? '澄清回答' : asString(p, 'kind') === 'Continue' ? '继续修改说明' : '补充要求'}（需求 v${String(p.requirementVersion ?? '')}）`
    case 'task.execution_reported':
      return `Agent 已提交候选成果：${asString(p, 'summary')}`
    case 'artifact.collected':
      return `已收集代码变更成果（${String(p.fileCount ?? 0)} 个文件，+${String(p.added ?? 0)} -${String(p.deleted ?? 0)}）`
    case 'validation.command_completed':
      return `验证命令完成：${asString(p, 'executable')}（退出码 ${String(p.exitCode ?? '')}）`
    case 'task.validated':
      return asString(p, 'summary') || '已完成自动化验证检查'
    case 'task.validation_rework':
      return `验证未通过，自动触发第 ${String(p.attempt ?? 1)} 次返工`
    case 'task.delivery_requested':
      return `已发起远端交付（需求 v${String(p.requirementVersion ?? '')}）`
    case 'task.delivery_verify_requested':
      return '已发起远端交付结果核实'
    case 'task.delivered':
      return `远端交付完成：${asString(p, 'target')}${asString(p, 'revision') ? `（${asString(p, 'revision')}）` : ''}`
    case 'task.delivery_uncertain':
      return `远端交付结果待核实：${asString(p, 'message')}`
    case 'task.delivery_failed':
      return `远端交付未完成：${asString(p, 'message')}`
    case 'task.interrupted':
      return `执行异常中断（已完成退出核查）：${asString(p, 'message')}`
    case 'task.cancel_requested':
      return '已请求停止执行，等待 Runner 确认进程退出'
    case 'task.cancelled':
      return '任务已取消'
    case 'task.retried':
      return '已发起重试运行'
    case 'task.failed':
      return `执行失败：${asString(p, 'message')}`
    case 'work.queued':
      return `工作已入队（${asString(p, 'kind')}）`
    case 'work.claimed':
      return `Runner 已领取工作（${asString(p, 'runnerId')} · 第 ${String(p.generation ?? 1)} 代）`
    case 'work.completed':
      return `阶段工作结束（${asString(p, 'status')}）`
    case 'work.lease_expired':
      return '工作租约已过期，等待核查'
    case 'work.exit_unconfirmed':
      return '进程退出尚未确认，进入待核查'
    case 'workspace.preparing':
      return '正在准备独立工作区'
    case 'workspace.checked_out':
      return '代码检出完成'
    case 'workspace.setup_completed':
      return `初始化命令 #${Number(p.index ?? 0) + 1} 执行完成`
    case 'workspace.inspected':
      return '已复用并核对既有工作区状态'
    case 'workspace.restored_from_artifact':
      return `已从成果存储重建工作区（第 ${String(p.generation ?? 1)} 代）`
    case 'workspace.cleaned':
      return `已按保留策略回收工作区（第 ${String(p.generation ?? 1)} 代）`
    case 'workspace.cleanup_skipped':
      return `已跳过自动清理并保留工作区：${asString(p, 'reason')}`
    case 'workspace.ready':
      return '工作区初始化完成，准备就绪'
    case 'runner.work_started':
      return `Runner 开始执行（${asString(p, 'kind')}）`
    case 'runner.work_finished':
      return `Runner 执行结束（${asString(p, 'status')}）`
    case 'runner.reconciled_running':
      return 'API 重启对账：保留原运行并续约继续执行'
    case 'runner.crashed_reconciled':
      return 'Runner 启动核查：已处理异常中断遗留进程清单'
    case 'agent.message':
      return 'Agent 输出'
    case 'agent.tool_call':
      return `工具活动：${asString(p, 'title') || '工具调用'}`
    case 'agent.plan':
      return 'Agent 更新执行计划'
    default:
      return event.type
  }
}

function tone(type: string) {
  if (type === 'task.failed' || type === 'task.delivery_failed' || type === 'task.interrupted') return 'danger'
  if (
    type === 'task.waiting_input' ||
    type === 'task.cancel_requested' ||
    type === 'task.dispatch_blocked' ||
    type === 'task.delivery_uncertain' ||
    type === 'task.validation_rework' ||
    type === 'workspace.cleanup_skipped'
  )
    return 'warning'
  if (
    type === 'task.assigned' ||
    type === 'workspace.ready' ||
    type === 'task.execution_reported' ||
    type === 'task.validated' ||
    type === 'task.delivered'
  )
    return 'success'
  if (type.startsWith('agent.') || type.startsWith('workspace.') || type === 'work.claimed')
    return 'info'
  return 'neutral'
}

function longText(event: TaskEventDto): string | null {
  const p = asObject(event.payload)
  if (event.type === 'agent.message') return asString(p, 'text')
  if (event.type === 'task.input_added') return asString(p, 'content')
  return null
}
</script>

<template>
  <div class="timeline">
    <p v-if="!events.length" class="empty-state">
      {{ emptyText || '暂无执行事件。' }}
    </p>
    <TransitionGroup v-else name="list-kinetic" tag="div" class="timeline-list">
      <div v-for="event in events" :key="event.eventId" class="timeline-item">
        <div class="timeline-rail" aria-hidden="true">
          <div class="timeline-dot" :class="tone(event.type)" />
          <div class="timeline-line" />
        </div>
        <div class="timeline-content">
          <div class="timeline-header">
            <span class="small muted mono">{{ date(event.createdAtUtc) }}</span>
            <strong class="timeline-title">{{ heading(event) }}</strong>
            <StatusBadge v-if="event.isReplay" tone="neutral">历史回放</StatusBadge>
          </div>
          <ToolCallPanel
            v-if="event.type === 'agent.tool_call'"
            :title="asString(asObject(event.payload), 'title') || '工具调用'"
            :kind="asString(asObject(event.payload), 'kind')"
            :status="asString(asObject(event.payload), 'status')"
            :payload="asObject(event.payload).raw ?? event.payload"
          />
          <div
            v-else-if="longText(event)"
            class="timeline-box"
          >
            <pre>{{
              expandedLogs[event.eventId] || (longText(event)?.length ?? 0) <= 1200
                ? longText(event)
                : longText(event)!.slice(0, 1200) + '\n…（长文本已折叠）'
            }}</pre>
            <button
              v-if="(longText(event)?.length ?? 0) > 1200"
              type="button"
              class="text-button"
              @click="expandedLogs[event.eventId] = !expandedLogs[event.eventId]"
            >
              {{ expandedLogs[event.eventId] ? '收起完整输出' : '展开完整输出' }}
            </button>
          </div>
          <ToolCallPanel
            v-else-if="event.type === 'workspace.setup_completed' || event.type === 'agent.plan' || event.type === 'task.execution_reported'"
            :title="event.type === 'workspace.setup_completed' ? '查看初始化命令日志' : event.type === 'agent.plan' ? '查看计划详情' : '查看成果报告详情'"
            :payload="event.payload"
          />
        </div>
      </div>
    </TransitionGroup>
  </div>
</template>
