import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { expect, it, vi } from 'vitest';
import fixture from '../../../Knowz.SelfHosted.Tests/Fixtures/portable-graph-v1.json';
import { EncryptedRecordWorkspace } from '../components/portability/EncryptedRecordWorkspace';
import { encodeBase64 } from '../lib/vendored/portable/portable';
import type { EncryptedRecordTransport } from '../lib/encrypted-record-api';

it.each([true, false])('honors the destination initial writer capability (%s)', async canSelectInitialWriter => {
  const record = fixture.sealedItems[0];
  const key = fixture.cryptoKeyCatalog[0];
  const vaultId = record.primaryVaultId;
  const catalog = { vaultId, revision: 'catalog-v1', canSelectInitialWriter, cryptoContexts: fixture.cryptoContexts,
    cryptoKeyCatalog: [{ ...key, custody: 'customer-held-public-only', sourceLifecycle: 'active' }],
    vaultCryptoContextLinks: fixture.vaultCryptoContextLinks };
  const transport = {
    contexts: vi.fn().mockResolvedValue(catalog),
    payload: vi.fn().mockResolvedValue({ ...catalog, revision: 'record-v1', ownerKind: 'knowledge', ownerId: record.id, record,
      payloadKeyReferences: fixture.payloadKeyReferences.filter(r => r.ownerKind === 'knowledge'), related: { comments: [], files: [], attachments: [], versions: [] } }),
    selectPrimary: vi.fn().mockResolvedValue({}),
  };
  render(<EncryptedRecordWorkspace scopeKey="test" vaultId={vaultId} knowledgeId={record.id} transport={transport as unknown as EncryptedRecordTransport} />);
  const input = await screen.findByLabelText('Private key or recovery phrase');
  fireEvent.change(input, { target: { value: encodeBase64(Uint8Array.from({ length: 32 }, (_, i) => i + 1)) } });
  fireEvent.click(screen.getByRole('button', { name: 'Unlock original generation' }));
  await screen.findByText('Original key unlocked in this session.');
  const button = screen.getByRole('button', { name: 'Use this original generation for new writes' });
  await waitFor(() => expect(button).toHaveProperty('disabled', !canSelectInitialWriter));
  fireEvent.click(button);
  expect(transport.selectPrimary).toHaveBeenCalledTimes(canSelectInitialWriter ? 1 : 0);
});
