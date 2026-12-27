import React, { useCallback, useEffect, useState } from 'react';
import { apiFetch } from '../api/client';

interface QuotaMetric {
  usedBytes: number;
  limitBytes: number;
  usedPercent: number;
  level: 'ok' | 'warn' | 'critical' | string;
  objects?: number;
  backend?: string;
  tableRows?: Record<string, number>;
}

interface QuotaStatusResponse {
  checkedAt: string;
  neon: QuotaMetric;
  backblazeB2: QuotaMetric;
  warnings: string[];
}

function fmtBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let idx = 0;
  let val = bytes;
  while (val >= 1024 && idx < units.length - 1) {
    val /= 1024;
    idx++;
  }
  return `${val.toFixed(val >= 100 || idx === 0 ? 0 : 2)} ${units[idx]}`;
}

function levelMeta(level: string, pct: number): { label: string; color: string; bg: string } {
  if (level === 'critical' || pct >= 90) {
    return { label: 'Nguy cấp (≥ 90%)', color: '#B91C1C', bg: '#FEE2E2' };
  }
  if (level === 'warn' || pct >= 75) {
    return { label: 'Cảnh báo (≥ 75%)', color: '#92400E', bg: '#FEF3C7' };
  }
  return { label: 'Ổn định', color: '#107C41', bg: '#E8F5EE' };
}

export function AdminQuotaCard() {
  const [data, setData] = useState<QuotaStatusResponse | null>(null);
  const [loading, setLoading] = useState<boolean>(true);
  const [error, setError] = useState<string>('');

  const load = useCallback(async () => {
    setLoading(true);
    setError('');
    try {
      const res = await apiFetch<QuotaStatusResponse>('/api/admin/ops/quota-status');
      setData(res);
    } catch (e: any) {
      setError(e?.message || 'Không thể tải thông tin dung lượng hệ thống.');
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void load();
  }, [load]);

  const renderBar = (title: string, metric: QuotaMetric, extra?: string) => {
    const pct = Math.max(0, Math.min(100, Number(metric.usedPercent || 0)));
    const st = levelMeta(metric.level, pct);
    return (
      <div style={{ marginBottom: 14 }}>
        <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 8, marginBottom: 6, flexWrap: 'wrap' }}>
          <strong style={{ fontSize: 13.5 }}>{title}</strong>
          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            <span style={{ fontSize: 12.5, color: 'var(--muted, #5A6475)' }}>
              {fmtBytes(metric.usedBytes)} / {fmtBytes(metric.limitBytes)} ({pct.toFixed(1)}%){extra ? ` · ${extra}` : ''}
            </span>
            <span style={{ fontSize: 11.5, fontWeight: 600, padding: '2px 8px', borderRadius: 4, color: st.color, background: st.bg }}>
              {st.label}
            </span>
          </div>
        </div>
        <div
          role="progressbar"
          aria-label={title}
          aria-valuemin={0}
          aria-valuemax={100}
          aria-valuenow={Math.round(pct)}
          style={{ height: 9, borderRadius: 5, background: '#E5E7EB', overflow: 'hidden' }}
        >
          <div style={{ width: `${pct}%`, height: '100%', background: st.color, transition: 'width .25s ease' }} />
        </div>
      </div>
    );
  };

  return (
    <section
      className="card"
      aria-label="Dung lượng hệ thống quản trị"
      style={{ marginTop: 18, padding: 18, border: '1px solid var(--border, #DDE2EA)', borderRadius: 8 }}
    >
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 12, marginBottom: 12, flexWrap: 'wrap' }}>
        <div>
          <h3 style={{ margin: 0, fontSize: 15 }}>Dung lượng hệ thống (Neon &amp; Backblaze B2)</h3>
          <p style={{ margin: '2px 0 0', fontSize: 12.5, color: 'var(--muted, #5A6475)' }}>
            Chỉ hiển thị với Quản trị viên · Cảnh báo tự động ở mốc 75% và 90% hạn mức máy chủ.
          </p>
        </div>
        <button
          type="button"
          className="btn sm ghost"
          onClick={() => void load()}
          disabled={loading}
          aria-busy={loading}
        >
          {loading ? 'Đang tải...' : 'Làm mới'}
        </button>
      </div>

      {loading && !data && (
        <div role="status" aria-live="polite" style={{ padding: '12px 0', fontSize: 13, color: 'var(--muted, #5A6475)' }}>
          Đang tải thông số dung lượng từ máy chủ...
        </div>
      )}

      {error && (
        <div role="alert" style={{ padding: '10px 12px', borderRadius: 6, background: '#FEE2E2', color: '#991B1B', fontSize: 13, display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 10 }}>
          <span>⚠ {error}</span>
          <button type="button" className="btn sm" onClick={() => void load()}>Thử lại</button>
        </div>
      )}

      {!loading && !error && !data && (
        <div style={{ padding: '10px 0', fontSize: 13, color: 'var(--muted, #5A6475)' }}>
          Chưa có dữ liệu thống kê dung lượng.
        </div>
      )}

      {data && (
        <>
          {renderBar(`Cơ sở dữ liệu (${data.neon.backend || 'PostgreSQL'})`, data.neon)}
          {renderBar('Lưu trữ đối tượng (Backblaze B2 / S3)', data.backblazeB2, `${data.backblazeB2.objects ?? 0} tệp`)}
          {data.warnings && data.warnings.length > 0 && (
            <div role="alert" style={{ marginTop: 10, padding: '10px 12px', borderRadius: 6, background: '#FEF3C7', color: '#92400E', fontSize: 12.5 }}>
              {data.warnings.map((w, i) => (
                <div key={i}>⚠ {w}</div>
              ))}
            </div>
          )}
        </>
      )}
    </section>
  );
}
