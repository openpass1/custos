<?php

declare(strict_types=1);

namespace Custos\Http\Web\Controller;

use Custos\Http\Response;
use Custos\Http\Web\Controller;

/** Problems (6.7): the open ones and the history of closed ones. */
final class ProblemsController extends Controller
{
    public const PER_PAGE = 50;
    /** The page refreshes its lists this often (seconds). */
    public const REFRESH_S = 15;

    public function index(): Response
    {
        $db = $this->app->db();
        $fields = 'p.*, a.hostname, a.display_name, a.time_zone, t.name AS task_name';
        $source = 'FROM problems p JOIN agents a ON a.id = p.agent_id
                   LEFT JOIN tasks t ON t.agent_id = p.agent_id AND t.id = p.task_id';
        $userId = (int) $this->user()['id'];
        $open = $db->all("SELECT $fields, v.occurrences AS seen $source LEFT JOIN problem_views v ON v.problem_id=p.id AND v.user_id=?
            WHERE p.closed_at IS NULL ORDER BY p.kind = 'error' DESC, p.opened_at DESC", [$userId]);
        foreach ($open as $problem) {
            if ((int) $problem['seen'] >= (int) $problem['occurrences']) {
                continue;
            }
            // Record the occurrence actually displayed. A concurrent repeat stays unread.
            $db->exec('INSERT INTO problem_views (user_id,problem_id,occurrences)
                SELECT ?,id,? FROM problems WHERE id=?
                ON DUPLICATE KEY UPDATE occurrences=GREATEST(problem_views.occurrences, VALUES(occurrences))',
                [$userId, $problem['occurrences'], $problem['id']]);
        }
        $page = $this->page();
        $closedTotal = (int) $db->value('SELECT COUNT(*) FROM problems WHERE closed_at IS NOT NULL');
        return $this->render('problems/index', [
            'section' => 'problems',
            'open' => $open,
            'closed' => $db->all("SELECT $fields $source WHERE p.closed_at IS NOT NULL ORDER BY p.closed_at DESC, p.id DESC LIMIT ? OFFSET ?",
                [self::PER_PAGE, ($page - 1) * self::PER_PAGE]),
            'page' => $page,
            'pages' => max(1, (int) ceil($closedTotal / self::PER_PAGE)),
            'live' => self::REFRESH_S,
        ], $this->t('problems.title'));
    }

    public function delete(string $id): Response
    {
        $db = $this->app->db();
        $db->transaction(function () use ($db, $id) {
            $problem = $db->one('SELECT agent_id,task_id,kind FROM problems WHERE id=? FOR UPDATE', [$id]);
            if ($problem !== null) {
                $db->exec('DELETE FROM problems WHERE id=?', [$id]);
                $this->audit('problem.delete', 'agent', $problem['agent_id'], ['id' => $id, 'task' => $problem['task_id'], 'kind' => $problem['kind']]);
            }
        });
        return $this->redirect('/problems');
    }
}
