import {
  HubConnectionBuilder,
  HubConnectionState,
  LogLevel,
  type HubConnection,
} from '@microsoft/signalr'
import type { TaskCardDto, TaskEventDto } from './contracts.generated'

let sharedConnection: HubConnection | null = null
let startPromise: Promise<void> | null = null

export async function getTaskHubConnection(): Promise<HubConnection> {
  if (!sharedConnection) {
    sharedConnection = new HubConnectionBuilder()
      .withUrl('/hubs/tasks')
      .withAutomaticReconnect([0, 1500, 3000, 5000, 10000])
      .configureLogging(LogLevel.Warning)
      .build()
  }
  if (sharedConnection.state === HubConnectionState.Disconnected) {
    startPromise ??= sharedConnection.start().finally(() => {
      startPromise = null
    })
    await startPromise
  } else if (startPromise) {
    await startPromise
  }
  return sharedConnection
}

export interface BoardSubscriptionHandlers {
  onUpdated: (cards: TaskCardDto[]) => void
  onReconnected?: () => void
  onStateChange?: (connected: boolean) => void
}

export async function subscribeBoard(handlers: BoardSubscriptionHandlers) {
  let active = true
  let connection: HubConnection | null = null
  const onBoardUpdated = (cards: TaskCardDto[]) => {
    if (active) handlers.onUpdated(cards)
  }
  const onReconnected = async () => {
    if (!active) return
    try {
      await connection?.invoke('SubscribeBoard')
      if (!active) return
      handlers.onStateChange?.(true)
      handlers.onReconnected?.()
    } catch { handlers.onStateChange?.(false) }
  }
  const onReconnecting = () => {
    if (active) handlers.onStateChange?.(false)
  }
  const onClose = () => {
    if (active) handlers.onStateChange?.(false)
  }

  try {
    connection = await getTaskHubConnection()
    if (!active) return () => {}
    connection.on('BoardUpdated', onBoardUpdated)
    connection.onreconnected(onReconnected)
    connection.onreconnecting(onReconnecting)
    connection.onclose(onClose)
    await connection.invoke('SubscribeBoard')
    handlers.onStateChange?.(true)
  } catch {
    handlers.onStateChange?.(false)
  }

  return () => {
    active = false
    if (!connection) return
    connection.off('BoardUpdated', onBoardUpdated)
    void connection.invoke('UnsubscribeBoard').catch(() => {})
  }
}

export interface TaskSubscriptionHandlers {
  onTaskUpdated: (card: TaskCardDto) => void
  onEventsAdded: (events: TaskEventDto[]) => void
  onReconnected?: () => void
  onStateChange?: (connected: boolean) => void
}

export async function subscribeTask(
  taskId: string,
  handlers: TaskSubscriptionHandlers,
) {
  let active = true
  let connection: HubConnection | null = null
  const onUpdated = (card: TaskCardDto) => {
    if (active && card.id === taskId) handlers.onTaskUpdated(card)
  }
  const onEvents = (events: TaskEventDto[]) => {
    if (active)
      handlers.onEventsAdded(events.filter((e) => e.taskId === taskId))
  }
  const onReconnected = async () => {
    if (!active) return
    try {
      await connection?.invoke('SubscribeTask', taskId)
      if (!active) return
      handlers.onStateChange?.(true)
      handlers.onReconnected?.()
    } catch { handlers.onStateChange?.(false) }
  }
  const onReconnecting = () => {
    if (active) handlers.onStateChange?.(false)
  }
  const onClose = () => {
    if (active) handlers.onStateChange?.(false)
  }

  try {
    connection = await getTaskHubConnection()
    if (!active) return () => {}
    connection.on('TaskUpdated', onUpdated)
    connection.on('TaskEventsAdded', onEvents)
    connection.onreconnected(onReconnected)
    connection.onreconnecting(onReconnecting)
    connection.onclose(onClose)
    await connection.invoke('SubscribeTask', taskId)
    handlers.onStateChange?.(true)
  } catch {
    handlers.onStateChange?.(false)
  }

  return () => {
    active = false
    if (!connection) return
    connection.off('TaskUpdated', onUpdated)
    connection.off('TaskEventsAdded', onEvents)
    void connection.invoke('UnsubscribeTask', taskId).catch(() => {})
  }
}
