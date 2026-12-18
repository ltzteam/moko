export interface SourceDocument {
  id: string;
  title: string;
  markdown: string;
  revision: number;
  created_at: string;
  updated_at: string;
}

export interface PlatformDraft {
  id: string;
  platform_id: string;
  source_revision: number;
  title: string | null;
  body: string;
  asset_ids: string[];
  tags: string[];
  config: Record<string, unknown>;
}

export interface TaskResult {
  task_id: string;
  platform_id: string;
  status: string;
  message: string | null;
}
