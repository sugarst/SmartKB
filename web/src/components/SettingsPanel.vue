<template>
  <div ref="settingsPanel" v-loading="loading" class="settings-panel">
    <div class="panel-head">
      <h3>RAG / Agent 运行时配置</h3>
      <el-tag size="small" type="info">配置版本 {{ effective?.version ?? '-' }}</el-tag>
      <el-button :icon="Refresh" size="small" text type="primary" @click="load">重新加载</el-button>
    </div>

    <el-alert type="info" :closable="false" show-icon class="tip">
      保存后<strong>立即对新问答生效</strong>，无需重启或重新发版（各实例最多 10 秒缓存延迟）。
      数据库连接串与 LLM / Rerank 的 ApiKey <strong>只走环境变量</strong>，不在此处配置。
      对话与嵌入模型均在「模型」页签配置。已有向量时，嵌入配置先保存为待应用值，重建成功后统一切换；期间继续使用原模型。
    </el-alert>

    <el-card shadow="never" class="section">
      <template #header>当前生效值（服务端返回）</template>
      <el-descriptions :column="descriptionColumns" size="small" border>
        <el-descriptions-item label="对话模型">{{ llmModel }}</el-descriptions-item>
        <el-descriptions-item label="对话模式">{{ llmEffective?.chatMode || '部署配置' }}</el-descriptions-item>
        <el-descriptions-item label="嵌入模式">{{ llmEffective?.embeddingMode || '部署配置' }}</el-descriptions-item>
        <el-descriptions-item label="嵌入模型">{{ llmEffective?.embeddingModel || '-' }}</el-descriptions-item>
        <el-descriptions-item label="向量维度">1024</el-descriptions-item>
        <el-descriptions-item label="嵌入端点">{{ llmEffective?.embeddingBaseUrl || '-' }}</el-descriptions-item>
        <el-descriptions-item label="TopK">{{ effective?.topK ?? '-' }}</el-descriptions-item>
        <el-descriptions-item label="候选池">{{ effective?.candidateTopK ?? '-' }}</el-descriptions-item>
        <el-descriptions-item label="混合检索">{{ yn(effective?.hybridEnabled) }}</el-descriptions-item>
        <el-descriptions-item label="元数据过滤">{{ yn(effective?.metadataFilterEnabled) }}</el-descriptions-item>
        <el-descriptions-item label="重排">{{ yn(effective?.rerankEnabled) }}</el-descriptions-item>
        <el-descriptions-item label="重排实现">{{ effective?.rerankProvider ?? '-' }}</el-descriptions-item>
        <el-descriptions-item label="温度">{{ effective?.temperature ?? '-' }}</el-descriptions-item>
        <el-descriptions-item label="最大输出">{{ effective?.maxOutputTokens ?? '-' }}</el-descriptions-item>
      </el-descriptions>
    </el-card>

    <el-tabs v-model="activeGroup">
      <el-tab-pane v-for="g in groups" :key="g.key" :label="g.label" :name="g.key">
        <component
          :is="section.title ? 'el-card' : 'section'"
          v-for="section in sectionsOf(g.key)"
          :key="section.key"
          :shadow="section.title ? 'never' : undefined"
          :aria-label="section.title"
          :class="{ 'model-config-section': !!section.title }"
        >
          <h4 v-if="section.title" class="model-group-title">{{ section.title }}</h4>
          <component
            :is="section.title ? 'div' : 'el-card'"
            v-for="item in section.items"
            :key="item.key"
            :shadow="section.title ? undefined : 'never'"
            class="item"
          >
            <div class="item-head">
              <div class="item-title">
                {{ item.label }}
                <el-tag size="small" :type="item.source === 'default' ? 'info' : 'warning'" effect="plain">
                  {{ item.source === 'pending' ? '待应用' : item.source === 'database' ? '已保存' : '默认值' }}
                </el-tag>
                <span v-if="item.updatedAt" class="updated">更新于 {{ fmtTime(item.updatedAt) }}</span>
              </div>
              <code class="key">{{ item.key }}</code>
            </div>

            <div class="item-body">
              <el-switch v-if="item.type === 'bool'" v-model="form[item.key]" />
              <el-select v-else-if="item.type === 'enum'" v-model="form[item.key]" class="compact-control">
                <el-option v-for="opt in enumOptions[item.key] || []" :key="opt.value"
                           :label="opt.label" :value="opt.value" />
              </el-select>
              <el-input v-else-if="item.key === 'rag.system_prompt'" v-model="form[item.key]"
                        type="textarea" :rows="10" resize="vertical" />
              <el-input v-else-if="item.type === 'int' || item.type === 'number'"
                        v-model="form[item.key]" type="number" :step="item.type === 'number' ? 0.1 : 1"
                        :disabled="item.key === 'llm.embedding.dims'"
                        class="compact-control" placeholder="留空恢复默认值" />
              <el-input v-else v-model="form[item.key]" class="text-control" />
              <span class="desc">{{ item.description }}</span>
            </div>
          </component>
          <div v-if="g.key === 'llm'" class="model-tools">
            <el-tag :type="keyConfigured[section.key] ? 'success' : 'info'" size="small">
              API Key：{{ keyConfigured[section.key] ? '已配置' : '未配置（本地服务可不配置）' }}
            </el-tag>
            <el-button :loading="testing === section.key" :disabled="!!testing" @click="testModel(section.key)">
              {{ section.key === 'embedding' ? '测试向量化' : '测试对话' }}
            </el-button>
          </div>
        </component>
        <el-alert v-if="g.key === 'llm' && rebuild" :type="rebuild.status === 'failed' ? 'error' : 'info'"
                  :closable="false" class="tip">
          嵌入模型：{{ rebuildLabels[rebuild.status] || rebuild.status }}
          <span v-if="['queued', 'running', 'completed'].includes(rebuild.status)">（{{ rebuild.completed }} / {{ rebuild.total }} 块）</span>
          <p v-if="rebuild.error">{{ rebuild.error }}</p>
          <div v-if="['pending', 'failed'].includes(rebuild.status)" class="model-tools">
            <el-button type="primary" :loading="rebuilding" :disabled="dirtyCount > 0" @click="startRebuild">
              {{ rebuild.status === 'failed' ? '重试重建并应用' : '重建并应用' }}
            </el-button>
            <el-button :disabled="dirtyCount > 0 || rebuilding" @click="cancelPending">放弃待应用配置</el-button>
          </div>
        </el-alert>
        <p v-if="g.key === 'llm'" class="model-hint">
          对话配置保存后对新请求生效。Local / Online 分别使用本地或在线服务，密钥由部署环境注入。
          嵌入维度固定为 1024；切换嵌入模型需要重新生成已有分块的向量，成功前不会替换旧向量。
        </p>
      </el-tab-pane>
    </el-tabs>

    <div class="actions">
      <el-button :icon="Check" type="primary" :disabled="dirtyCount === 0" :loading="saving" @click="save">
        保存修改<span v-if="dirtyCount">（{{ dirtyCount }} 项）</span>
      </el-button>
      <el-button :icon="Back" :disabled="dirtyCount === 0" @click="load">放弃修改</el-button>
      <el-button :icon="RefreshLeft" type="danger" plain :loading="saving" @click="reset">恢复全部默认值</el-button>
    </div>

  </div>
</template>

<script setup>
import { Back, Check, Refresh, RefreshLeft } from '@element-plus/icons-vue'
import { computed, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { api } from '../api'

const groups = [
  { key: 'llm', label: '模型' },
  { key: 'prompt', label: '提示词' },
  { key: 'retrieval', label: '检索' },
  { key: 'rerank', label: '重排' },
  { key: 'generation', label: '生成' }
]

const enumOptions = {
  'llm.embedding.mode': [
    { label: 'Local（本地 OpenAI 兼容服务）', value: 'Local' },
    { label: 'Online（在线 OpenAI 兼容接口）', value: 'Online' }
  ],
  'llm.chat.mode': [
    { label: 'Local（本地 Ollama / Foundry）', value: 'Local' },
    { label: 'Online（在线 OpenAI 兼容接口）', value: 'Online' }
  ],
  'rag.rerank_provider': [
    { label: 'Heuristic（零依赖，默认）', value: 'Heuristic' },
    { label: 'Api（外部 rerank 模型）', value: 'Api' }
  ]
}

const loading = ref(false)
const saving = ref(false)
const items = ref([])
const effective = ref(null)
const llmEffective = ref(null)
const activeGroup = ref('llm')
const form = reactive({})
const original = {}
const rebuild = ref(null)
const keyConfigured = reactive({ chat: false, embedding: false })
const testing = ref('')
const rebuilding = ref(false)
const rebuildLabels = { pending: '待重建', queued: '已排队', running: '重建中', failed: '重建失败', completed: '已应用', cancelled: '已放弃' }
let rebuildPoll

// 当前生效的对话模型（运行时配置已收敛为单一 Chat 块）
const llmModel = computed(() => llmEffective.value?.chatModel || '-')

const itemsOf = (group) => items.value.filter((i) => i.group === group)

function sectionsOf(group) {
  const groupItems = itemsOf(group)
  if (group !== 'llm') return [{ key: group, items: groupItems }]
  return [
    { key: 'chat', title: '对话模型配置', items: groupItems.filter(i => i.key.startsWith('llm.chat.')) },
    { key: 'embedding', title: '嵌入模型配置（向量化）', items: groupItems.filter(i => i.key.startsWith('llm.embedding.')) }
  ]
}

const yn = (v) => (v == null ? '-' : v ? '开启' : '关闭')
const fmtTime = (s) => (s ? s.replace('T', ' ').slice(0, 19) : '')

const isDirty = (item) =>
  String(original[item.key] ?? '') !== String(form[item.key] ?? '')

const dirtyCount = computed(() => items.value.filter(isDirty).length)

async function load() {
  loading.value = true
  try {
    const res = await api.settings.list()
    items.value = res.items || []
    effective.value = res.effective || null
    llmEffective.value = res.llm || null
    rebuild.value = res.embeddingRebuild || null
    keyConfigured.chat = !!res.chatKeyConfigured
    keyConfigured.embedding = !!res.embeddingKeyConfigured
    for (const item of items.value) {
      form[item.key] = item.value
      original[item.key] = item.value
    }
  } finally {
    loading.value = false
  }
}

function normalize(item, raw) {
  if (item.type !== 'int' && item.type !== 'number') return raw
  if (raw === '' || raw === null || raw === undefined) return null
  const n = Number(raw)
  if (Number.isNaN(n)) throw new Error(`${item.label} 必须是数字`)
  if (item.type === 'int' && !Number.isInteger(n)) throw new Error(`${item.label} 必须是整数`)
  return n
}

async function save() {
  const payload = {}
  try {
    for (const item of items.value) {
      if (isDirty(item)) payload[item.key] = normalize(item, form[item.key])
    }
  } catch (e) {
    ElMessage.error(e.message)
    return
  }
  if (Object.keys(payload).length === 0) return

  saving.value = true
  try {
    const res = await api.settings.update(payload)
    ElMessage.success(res?.message || '配置已保存，后续问答立即生效')
    await load()
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    saving.value = false
  }
}

async function reset() {
  const confirmed = await ElMessageBox.confirm(
    '将恢复提示词、模型及其他配置的默认值。如果嵌入模型发生变化，需要重建成功后才会应用。确定继续？',
    '恢复默认值', { type: 'warning' }
  ).then(() => true).catch(() => false)
  if (!confirmed) return
  saving.value = true
  try {
    await api.settings.reset()
    ElMessage.success('已恢复默认配置')
    await load()
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    saving.value = false
  }
}

async function testModel(kind) {
  testing.value = kind
  try {
    const prefix = `llm.${kind}.`
    const result = await api.settings.testModel({ kind, mode: form[prefix + 'mode'],
      baseUrl: form[prefix + 'base_url'], model: form[prefix + 'model'], dimensions: 1024 })
    ElMessage[result.success ? 'success' : 'error'](result.message)
  } catch (e) { ElMessage.error(e.message) }
  finally { testing.value = '' }
}

async function startRebuild() {
  const confirmed = await ElMessageBox.confirm('将为所有已有分块生成新向量。完成前继续使用原模型，失败可重试。确定开始？',
    '重建并应用嵌入模型', { type: 'warning' }).then(() => true).catch(() => false)
  if (!confirmed) return
  rebuilding.value = true
  try { await api.settings.rebuildEmbedding(); await load() }
  catch (e) { ElMessage.error(e.message) }
  finally { rebuilding.value = false }
}

async function cancelPending() {
  try { await api.settings.cancelEmbedding(); await load() }
  catch (e) { ElMessage.error(e.message) }
}

onMounted(async () => {
  await load()
  rebuildPoll = setInterval(async () => {
    if (!['queued', 'running'].includes(rebuild.value?.status) || dirtyCount.value > 0 || saving.value) return
    try { await load() } catch { /* 下次轮询重试 */ }
  }, 3000)
})

const settingsPanel = ref(null)
const descriptionColumns = ref(4)
let panelResizeObserver

onMounted(() => {
  panelResizeObserver = new ResizeObserver(([entry]) => {
    const width = entry.contentRect.width
    descriptionColumns.value = width <= 560 ? 1 : width <= 1000 ? 2 : 4
  })
  panelResizeObserver.observe(settingsPanel.value)
})

onBeforeUnmount(() => { panelResizeObserver?.disconnect(); clearInterval(rebuildPoll) })
</script>

<style scoped>
.settings-panel { width: 100%; min-width: 0; container-type: inline-size; }
.panel-head { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; margin-bottom: 14px; }
.panel-head h3 { margin: 0; flex: 1 1 220px; }
.tip { margin-bottom: 14px; }
.model-config-section { min-width: 0; margin-bottom: 10px; }
.model-tools { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; margin-top: 16px; }
.model-group-title { margin: 0 0 16px; padding-bottom: 12px; border-bottom: 1px solid var(--el-border-color-lighter); color: var(--el-text-color-primary); font-size: 14px; font-weight: 600; }
.model-config-section .item { margin-bottom: 0; }
.model-config-section .item + .item { margin-top: 20px; padding-top: 20px; border-top: 1px solid var(--el-border-color-lighter); }
.model-hint { margin: 12px 0; color: var(--el-text-color-secondary); font-size: 12px; line-height: 1.6; }
.item { min-width: 0; margin-bottom: 10px; }
.item-head { display: flex; flex-wrap: wrap; gap: 8px; justify-content: space-between; align-items: center; margin-bottom: 8px; }
.item-title { display: flex; flex-wrap: wrap; min-width: 0; align-items: center; gap: 8px; font-weight: 600; }
.key { min-width: 0; max-width: 100%; overflow-wrap: anywhere; color: #909399; font-size: 12px; background: #f5f7fa; padding: 2px 6px; border-radius: 3px; }
.updated { color: #c0c4cc; font-size: 11px; font-weight: 400; }
.item-body { display: flex; align-items: flex-start; gap: 14px; flex-wrap: wrap; }
.compact-control { width: 220px; max-width: 100%; }
.text-control { width: 320px; max-width: 100%; }
.desc { color: #909399; font-size: 12px; line-height: 20px; padding-top: 6px; flex: 1 1 240px; min-width: 0; overflow-wrap: anywhere; }
.actions { margin: 16px 0; display: flex; flex-wrap: wrap; gap: 8px; }
.actions .el-button { margin-left: 0; }
.section { min-width: 0; margin-bottom: 14px; }
.section :deep(.el-descriptions__table) { table-layout: fixed; }
.section :deep(.el-descriptions__cell) { overflow-wrap: anywhere; }
@container (max-width: 480px) {
  .actions .el-button { flex: 1 1 100%; }
}
</style>
